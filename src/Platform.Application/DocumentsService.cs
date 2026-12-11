using System.Globalization;
using System.Security.Cryptography;
using Platform.Domain.Documents;
using Platform.Domain.Extraction;
using Platform.Domain.Ledger;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;

namespace Platform.Application;

public sealed record ManualEntryInput(string? PartyName, Guid? PartyId, string Type, string? Direction, string Amount, string Currency, string Date,
    string? Description, int PageNumber, int? LineNumber, string? WrittenBalance);

public sealed record ManualObservationInput(string Text, string? ProbableMeaning, string? Amount, string? Currency, int PageNumber);

/// <summary>The accountant reads the page and types its lines (ADR-006). The result goes through the same review as any extraction.</summary>
public sealed record ManualExtractionRequest(IReadOnlyList<ManualEntryInput> Entries, IReadOnlyList<ManualObservationInput>? Observations,
    string? Category, string? DocumentDate);

public sealed record ReasonRequest(string Reason);

public sealed record DuplicateDecision(bool IsDuplicate);

public sealed record AssignRequest(Guid MerchantId);

public sealed record FieldCorrection(string? Value);

public sealed record PartyChoice(Guid PartyId);

public sealed record DocumentFile(Stream Content, string MimeType, string FileName);

public sealed class DocumentsService(IPlatformStore store, IFileStorage files, IClock clock, PlatformOptions options,
    AiExtractionOptions? ai = null, IExtractionQueue? queue = null)
{
    /// <summary>With automatic reading on, an assigned document goes straight to Processing and is queued after commit.</summary>
    private bool AutoRead => ai is { Enabled: true, AutoOnUpload: true } && queue is not null;

    public const string ManualPipeline = "manual-1";

    public async Task<IReadOnlyList<DocumentSummaryView>> ListAsync(string? status, Guid? merchantId, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        var documents = await s.ListDocumentsAsync(Input.OptionalEnum<DocumentStatus>(status, "status"),
            merchantId is { } m ? new MerchantId(m) : null, 500, ct);
        return documents.Select(d => d.ToSummary()).ToList();
    }

    public async Task<DocumentSummaryView> UploadAsync(Stream content, string fileName, Guid? merchantId, string sourceChannel, UserId by,
        CancellationToken ct = default)
    {
        Guard.Actor(by);
        using var buffer = new MemoryStream();
        await CopyLimitedAsync(content, buffer, options.MaxUploadBytes, ct);
        var bytes = buffer.ToArray();
        var sniffed = FileSniffer.Sniff(bytes) ?? throw new DomainException(new("DOC.UnsupportedType", "Upload a JPEG, PNG or PDF file."));
        var hash = new Sha256Hash(Convert.ToHexStringLower(SHA256.HashData(bytes)));
        var now = clock.Now;
        var key = $"documents/{now:yyyy}/{now:MM}/{Guid.CreateVersion7():N}{sniffed.Extension}";
        var name = string.IsNullOrWhiteSpace(fileName) ? "document" + sniffed.Extension : Path.GetFileName(fileName.Trim());

        await files.SaveAsync(key, new MemoryStream(bytes), ct);
        try
        {
            await using var s = await store.BeginAsync(by, ct);
            var document = Document.Receive(new OriginalFile(key, sniffed.MimeType, bytes.LongLength, hash, name), sourceChannel, by, now);
            if (sniffed is { WidthPx: { } w, HeightPx: { } h }) document.AddPage(w, h, 0, key, now);
            var duplicates = await s.FindDocumentsByHashAsync(hash, ct);
            if (duplicates.Count > 0) document.FlagDuplicate(duplicates[0], now);
            if (merchantId is { } m)
            {
                _ = await s.GetMerchantAsync(new MerchantId(m), ct) ?? throw new NotFoundException("Merchant");
                document.AssignTo(new MerchantId(m), now);
                if (AutoRead && !document.DuplicateSuspected) document.StartProcessing(now);   // a suspected copy waits for the accountant
            }
            else
            {
                document.MarkUnassigned(now);
            }
            await s.AddDocumentAsync(document, ct);
            await s.CommitAsync(ct);
            if (document.Status == DocumentStatus.Processing) queue!.Enqueue(document.Id);
            return document.ToSummary();
        }
        catch
        {
            await files.DeleteAsync(key, CancellationToken.None);   // nothing references the file: the document row was rolled back
            throw;
        }
    }

    public async Task<DocumentFile> OpenFileAsync(DocumentId id, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        var document = await s.GetDocumentAsync(id, ct) ?? throw new NotFoundException("Document");
        var stream = await files.OpenAsync(document.OriginalFile.StorageKey, ct) ?? throw new NotFoundException("Document file");
        return new DocumentFile(stream, document.OriginalFile.MimeType, document.OriginalFile.OriginalFileName);
    }

    public async Task<DocumentDetailView> GetAsync(DocumentId id, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        var document = await s.GetDocumentAsync(id, ct) ?? throw new NotFoundException("Document");
        return await DetailAsync(s, document, ct);
    }

    public async Task<DocumentDetailView> AssignAsync(DocumentId id, AssignRequest request, UserId by, CancellationToken ct = default)
    {
        var view = await MutateAsync(id, by, async (s, d) =>
        {
            var merchantId = new MerchantId(request.MerchantId);
            _ = await s.GetMerchantAsync(merchantId, ct) ?? throw new NotFoundException("Merchant");
            d.AssignTo(merchantId, clock.Now);
            if (AutoRead) d.StartProcessing(clock.Now);
        }, ct);
        if (AutoRead) queue!.Enqueue(id);
        return view;
    }

    public Task<DocumentDetailView> CancelAsync(DocumentId id, ReasonRequest request, UserId by, CancellationToken ct = default) =>
        MutateAsync(id, by, (_, d) => { d.Cancel(request.Reason, clock.Now); return Task.CompletedTask; }, ct);

    public Task<DocumentDetailView> ResolveDuplicateAsync(DocumentId id, DuplicateDecision request, UserId by, CancellationToken ct = default) =>
        MutateAsync(id, by, (_, d) => { d.ResolveDuplicate(request.IsDuplicate, clock.Now); return Task.CompletedTask; }, ct);

    public Task<DocumentDetailView> StartReviewAsync(DocumentId id, UserId by, CancellationToken ct = default) =>
        MutateAsync(id, by, (_, d) => { d.StartReview(clock.Now); return Task.CompletedTask; }, ct);

    public Task<DocumentDetailView> RejectAsync(DocumentId id, ReasonRequest request, UserId by, CancellationToken ct = default) =>
        MutateAsync(id, by, (_, d) => { d.Reject(request.Reason, clock.Now); return Task.CompletedTask; }, ct);

    public Task<DocumentDetailView> ApproveAsync(DocumentId id, UserId by, CancellationToken ct = default) =>
        MutateAsync(id, by, async (s, d) =>
        {
            var record = await s.GetCurrentExtractionAsync(d.Id, ct);
            Guard.Against(record is null, "DOC.NoExtraction", "Enter or extract the document's lines before approving it.");
            d.Approve(record!.UnresolvedEntryCount, clock.Now);
        }, ct);

    /// <summary>Records the accountant's reading of the page as a new extraction version (ADR-006).</summary>
    public async Task<DocumentDetailView> ManualExtractionAsync(DocumentId id, ManualExtractionRequest request, UserId by, CancellationToken ct = default)
    {
        Guard.Actor(by);
        Guard.Against(request.Entries.Count == 0 && (request.Observations?.Count ?? 0) == 0, "EXT.Empty", "Enter at least one line or note.");
        await using var s = await store.BeginAsync(by, ct);
        var document = await s.GetDocumentAsync(id, ct) ?? throw new NotFoundException("Document");
        var now = clock.Now;
        document.StartProcessing(now);                                     // X02: requires an assigned merchant
        var merchantId = document.MerchantId!.Value;
        var parties = await s.ListPartiesAsync(merchantId, ct);

        var run = ProcessingRun.Start(document.Id, ManualPipeline, null, null, null, now);
        var entries = new List<ExtractedEntry>();
        foreach (var input in request.Entries)
        {
            var type = Input.Enum<TransactionType>(input.Type, "type");
            var direction = TransactionTypeRules.FixedDirection(type) ?? Input.Enum<EntryDirection>(input.Direction, "direction");
            var amount = Input.Decimal(input.Amount, "amount");
            var currency = Input.Enum<CurrencyCode>(input.Currency, "currency");
            var date = Input.Date(input.Date, "date");
            var party = input.PartyId is { } pid ? parties.FirstOrDefault(p => p.Id.Value == pid) ?? throw new NotFoundException("Party") : null;
            var rawName = string.IsNullOrWhiteSpace(input.PartyName) ? party?.DisplayName : input.PartyName.Trim();

            var fields = new List<ExtractedField>
            {
                new(FieldPaths.Party, rawName),
                new(FieldPaths.Type, type.ToString()),
                new(FieldPaths.Direction, direction.ToString()),
                new(FieldPaths.Amount, amount.ToString(CultureInfo.InvariantCulture)),
                new(FieldPaths.Currency, currency.ToString()),
                new(FieldPaths.Date, Formats.Date(date)),
            };
            if (!string.IsNullOrWhiteSpace(input.Description)) fields.Add(new ExtractedField(FieldPaths.Description, input.Description.Trim()));
            var entry = new ExtractedEntry(rawName, new PageReference(document.Id, input.PageNumber, input.LineNumber), fields,
                Input.OptionalDecimal(input.WrittenBalance, "writtenBalance"));
            entry.ApplyMatchCandidates(party is not null ? [party.Id] : Candidates(parties, rawName));
            entries.Add(entry);
        }
        var observations = (request.Observations ?? [])
            .Select(o => new Observation(o.Text, new PageReference(document.Id, o.PageNumber), o.ProbableMeaning,
                Input.OptionalDecimal(o.Amount, "amount"), Input.OptionalEnum<CurrencyCode>(o.Currency, "currency")))
            .ToList();

        var previous = await s.GetCurrentExtractionAsync(document.Id, ct);
        var record = ExtractionRecord.CreateNext(document.Id, merchantId, run.Id, previous, entries, observations, now);
        run.RecordStage("manual-entry", true, null, now, now);
        run.Complete(true, now);
        if (Input.OptionalEnum<DocumentCategory>(request.Category, "category") is { } category) document.Classify(category, null, ClassifiedBy.Accountant);
        if (Input.OptionalDate(request.DocumentDate, "documentDate") is { } documentDate) document.SetDocumentDate(documentDate);
        document.ProcessingSucceeded(now);

        await s.UpdateDocumentAsync(document, ct);
        await s.AddProcessingRunAsync(run, merchantId, ct);
        await s.AddExtractionAsync(record, previous, ct);
        await s.CommitAsync(ct);
        return await DetailAsync(s, document, ct);
    }

    public Task<DocumentDetailView> ChoosePartyAsync(DocumentId id, ExtractedEntryId entryId, PartyChoice choice, UserId by, CancellationToken ct = default) =>
        ReviewAsync(id, by, async (s, d, record) =>
        {
            var party = await s.GetPartyAsync(record.MerchantId, new PartyId(choice.PartyId), ct) ?? throw new NotFoundException("Party");
            record.Entry(entryId).ConfirmParty(party.Id, by, clock.Now);
        }, ct);

    public Task<DocumentDetailView> ConfirmFieldAsync(DocumentId id, ExtractedEntryId entryId, string field, UserId by, CancellationToken ct = default) =>
        ReviewAsync(id, by, (_, _, record) =>
        {
            var entry = record.Entry(entryId);
            if (field == FieldPaths.Party)
            {
                Guard.Against(entry.MatchedPartyId is null, "X05.PartyNotMatched", "Choose the party before confirming it.");
                entry.ConfirmParty(entry.MatchedPartyId!.Value, by, clock.Now);
            }
            else entry.ConfirmField(field, by, clock.Now);
            return Task.CompletedTask;
        }, ct);

    /// <summary>Confirms every high-risk field the accountant has checked on screen (the party only if one is chosen).</summary>
    public Task<DocumentDetailView> ConfirmAllAsync(DocumentId id, ExtractedEntryId entryId, UserId by, CancellationToken ct = default) =>
        ReviewAsync(id, by, (_, _, record) =>
        {
            var entry = record.Entry(entryId);
            foreach (var field in entry.Fields.Values.Where(f => f.RiskLevel == RiskLevel.High && !f.IsConfirmed).ToList())
            {
                if (field.FieldPath == FieldPaths.Party)
                {
                    if (entry.MatchedPartyId is { } party) entry.ConfirmParty(party, by, clock.Now);
                }
                else entry.ConfirmField(field.FieldPath, by, clock.Now);
            }
            return Task.CompletedTask;
        }, ct);

    public Task<DocumentDetailView> CorrectFieldAsync(DocumentId id, ExtractedEntryId entryId, string field, FieldCorrection correction, UserId by,
        CancellationToken ct = default) =>
        ReviewAsync(id, by, (_, _, record) =>
        {
            record.CorrectField(entryId, field, string.IsNullOrWhiteSpace(correction.Value) ? null : correction.Value.Trim(), by, clock.Now);
            return Task.CompletedTask;
        }, ct);

    public Task<DocumentDetailView> RejectEntryAsync(DocumentId id, ExtractedEntryId entryId, ReasonRequest request, UserId by, CancellationToken ct = default) =>
        ReviewAsync(id, by, (_, _, record) => { record.RejectEntry(entryId, request.Reason, by, clock.Now); return Task.CompletedTask; }, ct);

    public Task<DocumentDetailView> IgnoreEntryAsync(DocumentId id, ExtractedEntryId entryId, UserId by, CancellationToken ct = default) =>
        ReviewAsync(id, by, (_, _, record) => { record.IgnoreEntry(entryId); return Task.CompletedTask; }, ct);

    /// <summary>
    /// Approves the entry and posts its transaction in the same database transaction (L07): approve (X04/X05) → draft with the approved
    /// values → attach this document → post (L09) → link the entry to the posted transaction. Any failure rolls everything back.
    /// </summary>
    public async Task<DocumentDetailView> ApproveEntryAsync(DocumentId id, ExtractedEntryId entryId, UserId by, CancellationToken ct = default)
    {
        Guard.Actor(by);
        await using var s = await store.BeginAsync(by, ct);
        var document = await s.GetDocumentAsync(id, ct) ?? throw new NotFoundException("Document");
        var record = await s.GetCurrentExtractionAsync(id, ct) ?? throw new NotFoundException("Extraction");
        var merchantId = record.MerchantId;
        var pending = record.Entry(entryId).ToProposal();
        Guard.Against(pending.PartyId is null, "X05.PartyNotMatched", "Choose the party before approval.");
        await s.LockPartyAsync(merchantId, pending.PartyId!.Value, ct);
        EnsureInReview(document);

        var now = clock.Now;
        record.ApproveEntry(entryId, by, now);
        var approved = record.Entry(entryId).ToProposal();
        var party = await s.GetPartyAsync(merchantId, approved.PartyId!.Value, ct) ?? throw new NotFoundException("Party");
        var tx = AccountTransaction.CreateDraft(merchantId,
            new NewTransaction(party, approved.Type, approved.Direction, approved.Amount, approved.Date, new IdempotencyKey($"entry:{entryId}"),
                approved.Description, null, entryId),
            by, now, options.Currencies);
        tx.AttachSupportingDocument(document.Id, document.MerchantId);
        tx.Post(by, now, clock.Today, await s.ListPartyTransactionsAsync(merchantId, party.Id, ct));
        record.MarkEntryPosted(entryId, tx);

        await s.UpdateDocumentAsync(document, ct);
        await s.AddTransactionAsync(tx, ct);
        await s.UpdateExtractionAsync(record, ct);
        await s.CommitAsync(ct);
        return await DetailAsync(s, document, ct);
    }

    public async Task<DocumentDetailView> EntryFromObservationAsync(DocumentId id, ObservationId observationId, UserId by, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(by, ct);
        var document = await s.GetDocumentAsync(id, ct) ?? throw new NotFoundException("Document");
        var record = await s.GetCurrentExtractionAsync(id, ct) ?? throw new NotFoundException("Extraction");
        EnsureInReview(document);
        record.CreateEntryFromObservation(observationId, by);
        await s.UpdateDocumentAsync(document, ct);
        await s.UpdateExtractionAsync(record, ct);
        await s.CommitAsync(ct);
        return await DetailAsync(s, document, ct);
    }

    private void EnsureInReview(Document document)
    {
        if (document.Status == DocumentStatus.AwaitingReview) document.StartReview(clock.Now);
        Guard.Against(document.Status != DocumentStatus.InReview, "DOC.NotInReview", $"The document is {document.Status}, not in review.");
    }

    private async Task<DocumentDetailView> ReviewAsync(DocumentId id, UserId by, Func<IStoreSession, Document, ExtractionRecord, Task> action,
        CancellationToken ct)
    {
        Guard.Actor(by);
        await using var s = await store.BeginAsync(by, ct);
        var document = await s.GetDocumentAsync(id, ct) ?? throw new NotFoundException("Document");
        var record = await s.GetCurrentExtractionAsync(id, ct) ?? throw new NotFoundException("Extraction");
        EnsureInReview(document);
        await action(s, document, record);
        await s.UpdateDocumentAsync(document, ct);
        await s.UpdateExtractionAsync(record, ct);
        await s.CommitAsync(ct);
        return await DetailAsync(s, document, ct);
    }

    private async Task<DocumentDetailView> MutateAsync(DocumentId id, UserId by, Func<IStoreSession, Document, Task> action, CancellationToken ct)
    {
        Guard.Actor(by);
        await using var s = await store.BeginAsync(by, ct);
        var document = await s.GetDocumentAsync(id, ct) ?? throw new NotFoundException("Document");
        await action(s, document);
        await s.UpdateDocumentAsync(document, ct);
        await s.CommitAsync(ct);
        return await DetailAsync(s, document, ct);
    }

    /// <summary>Reads after commit are allowed on the same session object: stores serve reads from their committed state.</summary>
    private static async Task<DocumentDetailView> DetailAsync(IStoreSession s, Document document, CancellationToken ct)
    {
        var record = await s.GetCurrentExtractionAsync(document.Id, ct);
        var runs = await s.ListProcessingRunsAsync(document.Id, ct);
        var posted = document.MerchantId is { } m ? await s.ListTransactionsOfDocumentAsync(m, document.Id, ct) : [];
        return new DocumentDetailView(document.ToSummary(), record is null ? null : ToView(record),
            runs.Select(r => new ProcessingRunView(r.Id.Value, r.PipelineVersion, r.StartedAt, r.CompletedAt, r.Succeeded, r.OcrProvider, r.Model,
                r.Stages.Select(st => new ProcessingStageView(st.Stage, st.Succeeded, st.Error)).ToList())).ToList(),
            posted.Select(t => t.Value).ToList());
    }

    private static ExtractionView ToView(ExtractionRecord record) =>
        new(record.Id.Value, record.Version, record.CreatedAt, record.Entries.Select(e => e.ToView()).ToList(),
            record.Observations.Select(o => o.ToView()).ToList(), record.UnresolvedEntryCount, BalanceWarnings(record));

    /// <summary>
    /// Written-balance check per currency in page/line order (warning only). The page's own first written balance is the starting
    /// point, so the check reports lines whose written balance does not follow from the lines above them.
    /// </summary>
    private static IReadOnlyList<BalanceWarningView> BalanceWarnings(ExtractionRecord record)
    {
        var lines = new List<(ExtractedEntry Entry, TransactionProposal Proposal)>();
        foreach (var entry in record.Entries.Where(e => e.Resolution is EntryResolution.Pending or EntryResolution.Approved))
        {
            try { lines.Add((entry, entry.ToProposal())); }
            catch (DomainException) { /* values not parseable yet: nothing to check */ }
        }
        var warnings = new List<BalanceWarningView>();
        foreach (var group in lines.GroupBy(l => l.Proposal.Amount.Currency))
        {
            var ordered = group.OrderBy(l => l.Entry.PageReference.PageNumber).ThenBy(l => l.Entry.PageReference.LineNumber ?? int.MaxValue).ToList();
            var first = ordered[0];
            var start = first.Entry.WrittenBalance is { } written
                ? new SignedBalance(written - first.Proposal.Direction.Sign() * first.Proposal.Amount.Amount, group.Key)
                : SignedBalance.Zero(group.Key);
            var discrepancies = WrittenBalanceChecker.Check(start,
                ordered.Select(l => new LedgerLineInput(l.Entry.Id, l.Proposal.Direction, l.Proposal.Amount, l.Entry.WrittenBalance)));
            warnings.AddRange(discrepancies.Select(d => new BalanceWarningView(d.EntryId.Value, Formats.Plain(d.Written)!, Formats.Plain(d.Computed)!,
                Formats.Plain(d.Difference)!)));
        }
        return warnings;
    }

    private static IReadOnlyCollection<PartyId> Candidates(IReadOnlyList<Party> parties, string? rawName) =>
        string.IsNullOrWhiteSpace(rawName) ? [] : parties.Where(p => p.IsKnownAs(rawName)).Select(p => p.Id).ToList();

    private static async Task CopyLimitedAsync(Stream source, Stream target, long limit, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            Guard.Against(total > limit, "DOC.TooLarge", $"Files are limited to {limit / (1024 * 1024)} MB.");
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        Guard.Against(total == 0, "DOC.EmptyFile", "File is empty.");
    }
}
