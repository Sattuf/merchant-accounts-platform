using System.Globalization;
using System.Text;
using Platform.Domain.Documents;
using Platform.Domain.Extraction;
using Platform.Domain.Ledger;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;

namespace Platform.Application;

// ───────────── Port: a model that reads a document page (ADR-007) ─────────────

/// <summary>The file to read and what helps reading it. Party names are spelling hints only, never instructions.</summary>
public sealed record ReadingRequest(byte[] Content, string MimeType, string MerchantName, string Today, IReadOnlyList<string> KnownPartyNames);

/// <summary>One line as the model read it. Every value is raw text; empty means "could not read". Confidence is 0..1 per field.</summary>
public sealed record ReadEntry(int PageNumber, int? LineNumber, string? PartyName, string? Type, string? Direction, string? Amount, string? Currency,
    string? Date, string? Description, string? WrittenBalance, IReadOnlyDictionary<string, decimal> Confidence);

public sealed record ReadObservation(string Text, string? ProbableMeaning, string? Amount, string? Currency, int PageNumber);

public sealed record PageReading(string? Category, string? DocumentDate, IReadOnlyList<ReadEntry> Entries, IReadOnlyList<ReadObservation> Observations)
{
    /// <summary>The model that actually answered, when the reader fell back to another of its models.</summary>
    public string? Model { get; init; }

    /// <summary>The shop or company name written on the paper (letterhead, stamp), if any.</summary>
    public string? IssuerName { get; init; }
}

/// <summary>A vision model that proposes the lines of a ledger page. Its output is a draft for the accountant, never a posting.</summary>
public interface IDocumentReader
{
    /// <summary>Short provider name for the processing run, e.g. "claude".</summary>
    string Provider { get; }

    string Model { get; }

    Task<PageReading> ReadAsync(ReadingRequest request, CancellationToken ct = default);
}

/// <summary>Runs AI extraction in the background, one document at a time.</summary>
public interface IExtractionQueue
{
    void Enqueue(DocumentId id);
}

/// <summary>Readers in the order they are tried (primary first, then fallbacks), and whether upload starts reading by itself.</summary>
public sealed record AiExtractionOptions(IReadOnlyList<IDocumentReader> Readers, bool AutoOnUpload)
{
    public bool Enabled => Readers.Count > 0;

    /// <summary>Hard limit for one provider attempt (its retries included); past it the next provider is tried.</summary>
    public TimeSpan ReaderTimeout { get; init; } = TimeSpan.FromMinutes(5);

    public static AiExtractionOptions Disabled { get; } = new([], false);
}

public sealed record AiStatusView(bool Enabled, bool AutoOnUpload, IReadOnlyList<string> Providers);

/// <summary>
/// Reads a document with the configured models: the first that succeeds wins; each attempt is a stage of the processing run.
/// The model call happens outside any database transaction; the document shows "Processing" meanwhile.
/// </summary>
public sealed class AiExtractionService(IPlatformStore store, IFileStorage files, IClock clock, AiExtractionOptions options)
{
    public const string PipelineVersion = "ai-1";
    public const string PromptVersion = "ledger-ar-3";

    /// <summary>Marks the note that carries the issuer's name as written on the paper; the web app reads it by this meaning.</summary>
    public const string IssuerMeaning = "اسم صاحب المستند على الورقة";

    public AiStatusView Status() => new(options.Enabled, options.AutoOnUpload, options.Readers.Select(r => $"{r.Provider}:{r.Model}").ToList());

    /// <summary>Moves the document to Processing so the queue can read it. Fails fast with a clear code when it cannot.</summary>
    public async Task<DocumentSummaryView> RequestAsync(DocumentId id, UserId by, CancellationToken ct = default)
    {
        Guard.Actor(by);
        Guard.Against(!options.Enabled, "EXT.AiDisabled", "No AI provider is configured. Set an API key for Claude or Gemini.");
        await using var s = await store.BeginAsync(by, ct);
        var document = await s.GetDocumentAsync(id, ct) ?? throw new NotFoundException("Document");
        // L07: a document with approved lines is never read again (checked here too, before paying for a model call).
        var current = await s.GetCurrentExtractionAsync(id, ct);
        Guard.Against(current?.Entries.Any(e => e.Resolution == EntryResolution.Approved) == true, "L07.ReprocessAfterApproval",
            "Entries of this document were already approved, so it cannot be read again.");
        document.StartProcessing(clock.Now);   // X02 (merchant assigned) + X07
        await s.UpdateDocumentAsync(document, ct);
        await s.CommitAsync(ct);
        return document.ToSummary();
    }

    /// <summary>Reads a document that is in Processing and writes the result as a new extraction version, or marks it Failed.</summary>
    public async Task ProcessAsync(DocumentId id, CancellationToken ct = default)
    {
        ReadingRequest request;
        UserId actor;
        await using (var s = await store.BeginAsync(null, ct))
        {
            var document = await s.GetDocumentAsync(id, ct);
            if (document is not { Status: DocumentStatus.Processing, MerchantId: { } merchantId }) return;   // cancelled or already done
            actor = document.UploadedBy;
            var merchant = await s.GetMerchantAsync(merchantId, ct) ?? throw new NotFoundException("Merchant");
            var parties = await s.ListPartiesAsync(merchantId, ct);
            await using var stream = await files.OpenAsync(document.OriginalFile.StorageKey, ct)
                ?? throw new DomainException(new("DOC.FileMissing", "The original file is missing from storage."));
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            request = new ReadingRequest(buffer.ToArray(), document.OriginalFile.MimeType, merchant.Name, Formats.Date(clock.Today),
                parties.Select(p => p.DisplayName).Order(StringComparer.Ordinal).ToList());
        }

        var stages = new List<(string Stage, bool Ok, string? Error, DateTimeOffset Start, DateTimeOffset End)>();
        PageReading? reading = null;
        IDocumentReader? used = null;
        foreach (var reader in options.Readers)
        {
            var start = clock.Now;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(options.ReaderTimeout);
            try
            {
                reading = await reader.ReadAsync(request, limit.Token);
                stages.Add(($"read:{reader.Provider}", true, null, start, clock.Now));
                used = reader;
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;   // shutting down: the document stays in Processing and is resumed on the next start
            }
            catch (OperationCanceledException)
            {
                stages.Add(($"read:{reader.Provider}", false, $"No answer within {options.ReaderTimeout.TotalSeconds:0} s.", start, clock.Now));
            }
            catch (Exception e)
            {
                stages.Add(($"read:{reader.Provider}", false, Short(e), start, clock.Now));
            }
        }

        await using var w = await store.BeginAsync(actor, ct);
        var doc = await w.GetDocumentAsync(id, ct);
        if (doc is not { Status: DocumentStatus.Processing, MerchantId: { } mid }) return;
        var now = clock.Now;
        var run = ProcessingRun.Start(doc.Id, PipelineVersion, used?.Provider ?? string.Join(",", options.Readers.Select(r => r.Provider)),
            reading?.Model ?? used?.Model, PromptVersion, stages.Count > 0 ? stages[0].Start : now);
        foreach (var st in stages) run.RecordStage(st.Stage, st.Ok, st.Error, st.Start, st.End);

        ExtractionRecord? record = null;
        ExtractionRecord? previous = null;
        if (reading is not null)
        {
            try
            {
                var parties = await w.ListPartiesAsync(mid, ct);
                previous = await w.GetCurrentExtractionAsync(doc.Id, ct);
                var (entries, observations) = Build(doc.Id, reading, parties);
                record = ExtractionRecord.CreateNext(doc.Id, mid, run.Id, previous, entries, observations, now);
                if (ReadingMapper.Category(reading.Category) is { } category && doc.Classification.ClassifiedBy != ClassifiedBy.Accountant)
                {
                    doc.Classify(category, null, ClassifiedBy.Model);
                }
                if (doc.DocumentDate is null && ReadingMapper.Date(reading.DocumentDate) is { } date) doc.SetDocumentDate(date);
                run.RecordStage("map", true, null, now, now);
            }
            catch (DomainException e)
            {
                record = null;
                run.RecordStage("map", false, $"{e.Code}: {e.Message}", now, now);
            }
        }
        run.Complete(record is not null, now);
        if (record is not null) doc.ProcessingSucceeded(now);
        else doc.ProcessingFailed(now);

        await w.UpdateDocumentAsync(doc, ct);
        await w.AddProcessingRunAsync(run, mid, ct);
        if (record is not null) await w.AddExtractionAsync(record, previous, ct);
        await w.CommitAsync(ct);
    }

    /// <summary>Documents left in Processing (e.g. by a restart) — the queue reads them again.</summary>
    public async Task<IReadOnlyList<DocumentId>> PendingAsync(CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        return (await s.ListDocumentsAsync(DocumentStatus.Processing, null, 500, ct)).Select(d => d.Id).ToList();
    }

    internal static (List<ExtractedEntry> Entries, List<Observation> Observations) Build(DocumentId documentId, PageReading reading,
        IReadOnlyList<Party> parties)
    {
        var entries = new List<ExtractedEntry>();
        var observations = reading.Observations
            .Where(o => !string.IsNullOrWhiteSpace(o.Text))
            .Select(o => new Observation(o.Text.Trim(), new PageReference(documentId, Math.Max(1, o.PageNumber)), Blank(o.ProbableMeaning),
                ReadingMapper.Amount(o.Amount), ReadingMapper.Currency(o.Currency)))
            .ToList();
        if (!string.IsNullOrWhiteSpace(reading.IssuerName))
            observations.Add(new Observation(reading.IssuerName.Trim(), new PageReference(documentId, 1), IssuerMeaning, null, null));

        foreach (var e in reading.Entries)
        {
            var type = ReadingMapper.Type(e.Type);
            var direction = (type is { } t ? TransactionTypeRules.FixedDirection(t) : null) ?? ReadingMapper.Direction(e.Direction);
            var amount = ReadingMapper.Amount(e.Amount);
            var currency = ReadingMapper.Currency(e.Currency);
            var date = ReadingMapper.Date(e.Date);
            var name = Blank(e.PartyName);
            var page = new PageReference(documentId, Math.Max(1, e.PageNumber), e.LineNumber is > 0 ? e.LineNumber : null);

            // Nothing usable on the line (no amount, no name): keep it visible as a note instead of an empty proposal.
            if (amount is null && name is null)
            {
                observations.Add(new Observation(Describe(e), page, "سطر لم يُقرأ بوضوح", null, currency));
                continue;
            }

            var fields = new List<ExtractedField>
            {
                Field(FieldPaths.Party, name, e, "party"),
                // A value the model gave but we could not understand stays as written, so the accountant sees and corrects it.
                Field(FieldPaths.Type, type?.ToString() ?? Blank(e.Type), e, "type"),
                Field(FieldPaths.Direction, direction?.ToString() ?? Blank(e.Direction), e, "direction"),
                Field(FieldPaths.Amount, amount?.ToString(CultureInfo.InvariantCulture) ?? Blank(e.Amount), e, "amount"),
                Field(FieldPaths.Currency, currency?.ToString() ?? Blank(e.Currency), e, "currency"),
                Field(FieldPaths.Date, date is { } d ? Formats.Date(d) : Blank(e.Date), e, "date"),
            };
            if (Blank(e.Description) is { } description) fields.Add(Field(FieldPaths.Description, description, e, "description"));
            var entry = new ExtractedEntry(name, page, fields, ReadingMapper.Amount(e.WrittenBalance));
            entry.ApplyMatchCandidates(string.IsNullOrWhiteSpace(name) ? [] : parties.Where(p => p.IsKnownAs(name)).Select(p => p.Id).ToList());
            entries.Add(entry);
        }
        return (entries, observations);
    }

    private static ExtractedField Field(string path, string? value, ReadEntry entry, string key) =>
        new(path, value, null, entry.Confidence.TryGetValue(key, out var c) ? new Confidence(Math.Clamp(c, 0m, 1m), ConfidenceSource.Model) : null);

    private static string Describe(ReadEntry e) =>
        string.Join(" · ", new[] { e.PartyName, e.Description, e.Amount, e.Currency, e.Date }.Where(v => !string.IsNullOrWhiteSpace(v)).DefaultIfEmpty("—"));

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Short(Exception e)
    {
        var text = e is DomainException d ? $"{d.Code}: {d.Message}" : $"{e.GetType().Name}: {e.Message}";
        return text.Length <= 500 ? text : text[..500];
    }
}

/// <summary>Tolerant conversion of model output (Arabic-Indic digits, separators, Arabic names) into domain values. Unknown → null.</summary>
public static class ReadingMapper
{
    public static decimal? Amount(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new StringBuilder();
        foreach (var ch in raw.Trim())
        {
            if (ch is >= '٠' and <= '٩') sb.Append((char)('0' + (ch - '٠')));
            else if (ch is >= '۰' and <= '۹') sb.Append((char)('0' + (ch - '۰')));
            else if (ch is '٫') sb.Append('.');
            else if (ch is ',' or '٬' or ' ' or ' ' or '\'') continue;
            else sb.Append(ch);
        }
        var text = sb.ToString();
        return decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : null;
    }

    public static CurrencyCode? Currency(string? raw)
    {
        var v = Norm(raw);
        if (v.Length == 0) return null;
        if (Enum.TryParse<CurrencyCode>(v.Replace(' ', '_'), true, out var code) && Enum.IsDefined(code)) return code;
        return v switch
        {
            "$" or "دولار" or "دولار امريكي" or "دولار أمريكي" => CurrencyCode.USD,
            "تركي" or "ليره تركيه" or "ليرة تركية" or "₺" or "tl" => CurrencyCode.TRY,
            "ليره جديده" or "ليرة جديدة" or "سوري جديد" => CurrencyCode.SYP,
            "ليره قديمه" or "ليرة قديمة" or "سوري قديم" => CurrencyCode.SYP_OLD,
            "ليره سوريه" or "ليرة سورية" or "سوري" or "ل.س" => CurrencyCode.SYP_UNSPECIFIED,
            _ => null,
        };
    }

    public static TransactionType? Type(string? raw) =>
        Enum.TryParse<TransactionType>(Norm(raw), true, out var t) && Enum.IsDefined(t) && !TransactionTypeRules.IsSystemOnly(t) ? t : null;

    public static EntryDirection? Direction(string? raw) => Norm(raw) switch
    {
        "debit" or "عليه" => EntryDirection.Debit,
        "credit" or "له" => EntryDirection.Credit,
        _ => null,
    };

    public static DocumentCategory? Category(string? raw) =>
        Enum.TryParse<DocumentCategory>(Norm(raw), true, out var c) && Enum.IsDefined(c) && c != DocumentCategory.Unknown ? c : null;

    public static BusinessDate? Date(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var ascii = new string(raw.Trim().Select(ch => ch is >= '٠' and <= '٩' ? (char)('0' + (ch - '٠')) : ch).ToArray());
        return DateOnly.TryParseExact(ascii, Formats.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
               && d.Year is >= 2000 and <= 2100
            ? new BusinessDate(d)
            : null;
    }

    private static string Norm(string? raw) => (raw ?? "").Trim().ToLowerInvariant();
}
