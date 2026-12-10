using Platform.Application;
using Platform.Domain.Currency;
using Platform.Domain.Documents;
using Platform.Domain.Extraction;
using Platform.Domain.Ledger;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;
using Platform.Domain.Statements;
using Platform.Domain.Tenancy;

namespace Platform.Infrastructure.Persistence;

/// <summary>Aggregate ⇄ rows. Shared by the PostgreSQL and in-memory stores so both exercise the same mapping.</summary>
internal static class RowMapper
{
    private static T E<T>(string value) where T : struct, Enum => Enum.Parse<T>(value, ignoreCase: false);

    // ───── Identity ─────
    public static UserRow ToRow(AppUser u) => new(u.Id.Value, u.Email, u.DisplayName, u.PasswordHash, u.TotpSecret, u.PendingTotpSecret,
        u.IsActive, u.IsPlatformAdmin, u.CreatedAt, u.LastLoginAt);

    public static AppUser FromRow(UserRow r) => new()
    {
        Id = new UserId(r.Id), Email = r.Email, DisplayName = r.DisplayName, PasswordHash = r.PasswordHash, TotpSecret = r.TotpSecret,
        PendingTotpSecret = r.PendingTotpSecret, IsActive = r.IsActive, IsPlatformAdmin = r.IsPlatformAdmin, CreatedAt = r.CreatedAt,
        LastLoginAt = r.LastLoginAt,
    };

    // ───── Tenancy ─────
    public static MerchantRow ToRow(Merchant m) => new(m.Id.Value, m.Name, m.Settings.DefaultRatePolicy.ToString(),
        m.Settings.ByDirection.OnReceive.ToString(), m.Settings.ByDirection.OnPay.ToString(), m.Settings.DefaultStatementDisplayMode.ToString(),
        m.CreatedAt, m.CreatedBy.Value);

    public static Merchant FromRow(MerchantRow r) => Merchant.Restore(new MerchantId(r.Id), r.Name,
        new MerchantSettings(E<RatePolicy>(r.DefaultRatePolicy), new ByDirectionMapping(E<RateSide>(r.ByDirectionOnReceive), E<RateSide>(r.ByDirectionOnPay)),
            E<StatementDisplayMode>(r.DefaultStatementDisplayMode)),
        r.CreatedAt, new UserId(r.CreatedBy));

    // ───── Parties ─────
    public static PartyRow ToRow(Party p) => new(p.Id.Value, p.MerchantId.Value, p.DisplayName, p.Roles.HasFlag(PartyRole.Customer),
        p.Roles.HasFlag(PartyRole.Supplier), p.RatePolicy?.ToString(), p.StatementDisplayMode?.ToString(), p.CreatedAt);

    public static IEnumerable<PartyAliasRow> AliasRows(Party p) =>
        p.Aliases.Select(a => new PartyAliasRow(Guid.CreateVersion7(), p.MerchantId.Value, p.Id.Value, a.Alias, a.NormalizedAlias));

    public static Party FromRow(PartyRow r, IEnumerable<PartyAliasRow> aliases) => Party.Restore(new PartyId(r.Id), new MerchantId(r.MerchantId),
        r.DisplayName, (r.IsCustomer ? PartyRole.Customer : 0) | (r.IsSupplier ? PartyRole.Supplier : 0),
        r.RatePolicy is null ? null : E<RatePolicy>(r.RatePolicy), r.StatementDisplayMode is null ? null : E<StatementDisplayMode>(r.StatementDisplayMode),
        aliases.Select(a => new PartyAlias(a.Alias, a.NormalizedAlias)), r.CreatedAt);

    // ───── Rates ─────
    public static QuoteRow ToRow(ExchangeRateQuote q) => new(q.Id.Value, q.Pair.Base.ToString(), q.Pair.Quote.ToString(), q.BuyRate, q.SellRate,
        q.QuotedAt, q.Source.ToString(), q.EnteredBy.Value, q.EnteredAt, q.SupersededBy?.Value);

    public static ExchangeRateQuote FromRow(QuoteRow r) => ExchangeRateQuote.Restore(new RateQuoteId(r.Id),
        new CurrencyPair(E<CurrencyCode>(r.BaseCurrency), E<CurrencyCode>(r.QuoteCurrency)), r.BuyRate, r.SellRate, r.QuotedAt,
        E<RateSource>(r.Source), new UserId(r.EnteredBy), r.EnteredAt, r.SupersededBy is { } s ? new RateQuoteId(s) : null);

    // ───── Ledger ─────
    public static TransactionRow ToRow(AccountTransaction t) => new(t.Id.Value, t.MerchantId.Value, t.PartyId.Value, t.Type.ToString(),
        t.Direction.ToString(), t.Amount.Amount, t.Amount.Currency.ToString(), t.TransactionDate.Value, t.Description,
        DomainJson.Serialize(t.Lines), t.Status.ToString(), t.Origin.ToString(), t.SourceExtractedEntryId?.Value, t.ConversionId?.Value,
        t.ReversalOfId?.Value, t.ReversedById?.Value, t.ReversalReason, t.RecordedAt, t.RecordedBy.Value, t.PostedAt, t.PostedBy?.Value,
        t.IdempotencyKey.Value);

    public static AccountTransaction FromRow(TransactionRow r, IEnumerable<Guid> documents) => AccountTransaction.Restore(new AccountTransaction.State(
        new TransactionId(r.Id), new MerchantId(r.MerchantId), new PartyId(r.PartyId), E<TransactionType>(r.Type), E<EntryDirection>(r.Direction),
        new Money(r.Amount, E<CurrencyCode>(r.Currency)), new BusinessDate(r.TransactionDate), r.Description,
        DomainJson.Deserialize<List<TransactionLine>>(r.LinesJson), E<TransactionStatus>(r.Status), E<TransactionOrigin>(r.Origin),
        r.SourceExtractedEntryId is { } s ? new ExtractedEntryId(s) : null, r.ConversionId is { } c ? new ConversionId(c) : null,
        r.ReversalOfId is { } ro ? new TransactionId(ro) : null, r.ReversedById is { } rb ? new TransactionId(rb) : null, r.ReversalReason,
        documents.Select(d => new DocumentId(d)).ToList(), r.RecordedAt, new UserId(r.RecordedBy), r.PostedAt,
        r.PostedBy is { } pb ? new UserId(pb) : null, new IdempotencyKey(r.IdempotencyKey)));

    public static ConversionRow ToRow(CurrencyConversion c) => new(c.Id.Value, c.MerchantId.Value, c.PartyId.Value, c.Kind.ToString(),
        c.Source.Amount, c.Source.Currency.ToString(), c.Target.Amount, c.Target.Currency.ToString(),
        c.Rate is null ? null : DomainJson.Serialize(c.Rate), c.RelatedPaymentId?.Value, c.Description, c.Date.Value, c.Status.ToString(),
        c.PostedAt, c.PostedBy?.Value, c.ReversedAt, c.IdempotencyKey.Value);

    public static CurrencyConversion FromRow(ConversionRow r, IReadOnlyCollection<AccountTransaction> legs) => CurrencyConversion.Restore(
        new ConversionId(r.Id), new MerchantId(r.MerchantId), new PartyId(r.PartyId), E<ConversionKind>(r.Kind),
        new Money(r.SourceAmount, E<CurrencyCode>(r.SourceCurrency)), new Money(r.TargetAmount, E<CurrencyCode>(r.TargetCurrency)),
        r.RateSnapshotJson is null ? null : DomainJson.Deserialize<RateSnapshot>(r.RateSnapshotJson),
        r.RelatedPaymentId is { } p ? new TransactionId(p) : null, new BusinessDate(r.ConversionDate), r.Description, E<TransactionStatus>(r.Status),
        r.PostedAt, r.PostedBy is { } pb ? new UserId(pb) : null, r.ReversedAt, new IdempotencyKey(r.IdempotencyKey), legs);

    // ───── Documents ─────
    public static DocumentRow ToRow(Document d) => new(d.Id.Value, d.MerchantId?.Value, d.Status.ToString(), d.DuplicateSuspected, d.DuplicateOf?.Value,
        d.OriginalFile.StorageKey, d.OriginalFile.MimeType, d.OriginalFile.SizeBytes, d.OriginalFile.Sha256.Value, d.OriginalFile.OriginalFileName,
        d.Classification.Category.ToString(), d.Classification.Confidence?.Value, d.Classification.ClassifiedBy.ToString(), d.DocumentDate?.Value,
        d.ReceivedAt, d.SourceChannel, d.UploadedBy.Value, d.ClosingReason);

    public static IEnumerable<DocumentPageRow> PageRows(Document d, Guid merchantId) =>
        d.Pages.Select(p => new DocumentPageRow(p.Id.Value, merchantId, d.Id.Value, p.PageNumber, p.WidthPx, p.HeightPx, p.RotationDegrees));

    public static IEnumerable<DocumentAssetRow> AssetRows(Document d, Guid merchantId) =>
        d.Pages.SelectMany(p => p.Assets.Select(a => new DocumentAssetRow(Guid.CreateVersion7(), merchantId, p.Id.Value, a.Kind.ToString(), a.StorageKey, a.CreatedAt)));

    public static Document FromRow(DocumentRow r, IEnumerable<DocumentPageRow> pages, IEnumerable<DocumentAssetRow> assets)
    {
        var assetsByPage = assets.ToLookup(a => a.PageId);
        var classifiedBy = E<ClassifiedBy>(r.ClassifiedBy);
        return Document.Restore(new DocumentId(r.Id), r.MerchantId is { } m ? new MerchantId(m) : null,
            new OriginalFile(r.StorageKey, r.MimeType, r.SizeBytes, new Sha256Hash(r.Sha256.Trim()), r.OriginalFileName),
            new DocumentClassification(E<DocumentCategory>(r.Category),
                r.CategoryConfidence is { } c ? new Confidence(c, classifiedBy == ClassifiedBy.Model ? ConfidenceSource.Model : ConfidenceSource.Rule) : null,
                classifiedBy),
            E<DocumentStatus>(r.Status), r.DuplicateSuspected, r.DuplicateOf is { } dup ? new DocumentId(dup) : null,
            pages.Select(p => DocumentPage.Restore(new DocumentPageId(p.Id), p.PageNumber, p.WidthPx, p.HeightPx, p.RotationDeg,
                assetsByPage[p.Id].OrderBy(a => a.CreatedAt).Select(a => new DocumentAsset(E<DocumentAssetKind>(a.Kind), a.StorageKey, a.CreatedAt)))),
            r.DocumentDate is { } dd ? new BusinessDate(dd) : null, r.ReceivedAt, r.SourceChannel, new UserId(r.UploadedBy), r.ClosingReason);
    }

    public static ProcessingRunRow ToRow(ProcessingRun run, Guid merchantId) => new(run.Id.Value, merchantId, run.DocumentId.Value, run.PipelineVersion,
        run.OcrProvider, run.Model, run.PromptVersion, DomainJson.Serialize(run.Stages), run.StartedAt, run.CompletedAt, run.Succeeded);

    public static ProcessingRun FromRow(ProcessingRunRow r) => ProcessingRun.Restore(new ProcessingRunId(r.Id), new DocumentId(r.DocumentId),
        r.PipelineVersion, r.OcrProvider, r.Model, r.PromptVersion, DomainJson.Deserialize<List<ProcessingStage>>(r.StagesJson), r.StartedAt,
        r.CompletedAt, r.Succeeded);

    // ───── Extraction ─────
    public static ExtractionRecordRow ToRow(ExtractionRecord x) => new(x.Id.Value, x.MerchantId.Value, x.DocumentId.Value, x.ProcessingRunId.Value,
        x.Version, x.IsCurrent, x.CreatedAt);

    public static EntryRow ToRow(ExtractedEntry e, ExtractionRecord x) => new(e.Id.Value, x.MerchantId.Value, x.Id.Value, e.PartyNameRaw,
        e.MatchedPartyId?.Value, e.MatchCandidates.Select(c => c.Value).ToArray(), e.WrittenBalance, e.PageReference.PageNumber,
        e.PageReference.LineNumber, DomainJson.Serialize(e.Items), e.Resolution.ToString(), e.ResolutionReason, e.PostedTransactionId?.Value,
        e.CreatedFromObservationId?.Value, e.CreatedManuallyBy?.Value);

    public static IEnumerable<FieldRow> FieldRows(ExtractedEntry e, ExtractionRecord x) =>
        e.Fields.Values.Select(f => new FieldRow(Guid.CreateVersion7(), x.MerchantId.Value, e.Id.Value, f.FieldPath, f.ExtractedValue, f.CorrectedValue,
            f.ApprovedValue, f.BoundingBox is { } b ? DomainJson.Serialize(b) : null, f.Confidence?.Value, f.Confidence?.Source.ToString(),
            f.RiskLevel.ToString(), f.IsConfirmed, f.ReviewedBy?.Value, f.ReviewedAt));

    public static ObservationRow ToRow(Observation o, ExtractionRecord x) => new(o.Id.Value, x.MerchantId.Value, x.Id.Value, o.Text, o.ProbableMeaning,
        o.Amount, o.Currency?.ToString(), o.PageReference.PageNumber);

    public static ExtractionRecord FromRow(ExtractionRecordRow r, IEnumerable<EntryRow> entries, IEnumerable<FieldRow> fields, IEnumerable<ObservationRow> observations)
    {
        var documentId = new DocumentId(r.DocumentId);
        var fieldsByEntry = fields.ToLookup(f => f.ExtractedEntryId);
        var restoredEntries = entries.Select(e => ExtractedEntry.Restore(new ExtractedEntry.State(
            new ExtractedEntryId(e.Id), e.PartyNameRaw, e.MatchedPartyId is { } mp ? new PartyId(mp) : null,
            e.MatchCandidates.Select(c => new PartyId(c)).ToList(), e.WrittenBalance, new PageReference(documentId, e.PageNumber, e.LineNumber),
            fieldsByEntry[e.Id].Select(f => ExtractedField.Restore(f.FieldPath, f.ExtractedValue, f.CorrectedValue, f.ApprovedValue,
                f.BboxJson is null ? null : DomainJson.Deserialize<BoundingBox>(f.BboxJson),
                f.Confidence is { } c ? new Confidence(c, E<ConfidenceSource>(f.ConfidenceSource ?? nameof(ConfidenceSource.Model))) : null,
                E<RiskLevel>(f.RiskLevel), f.IsConfirmed, f.ReviewedBy is { } rb ? new UserId(rb) : null, f.ReviewedAt)).ToList(),
            DomainJson.Deserialize<List<ExtractedInvoiceItem>>(e.ItemsJson), E<EntryResolution>(e.Resolution), e.ResolutionReason,
            e.PostedTransactionId is { } pt ? new TransactionId(pt) : null, e.CreatedFromObservationId is { } ob ? new ObservationId(ob) : null,
            e.CreatedManuallyBy is { } mb ? new UserId(mb) : null))).ToList();
        var restoredObservations = observations.Select(o => Observation.Restore(new ObservationId(o.Id), o.Text, new PageReference(documentId, o.PageNumber),
            o.ProbableMeaning, o.Amount, o.Currency is null ? null : E<CurrencyCode>(o.Currency))).ToList();
        return ExtractionRecord.Restore(new ExtractionRecordId(r.Id), documentId, new MerchantId(r.MerchantId), new ProcessingRunId(r.ProcessingRunId),
            r.Version, r.IsCurrent, r.CreatedAt, restoredEntries, restoredObservations);
    }

    // ───── Statements ─────
    public static StatementRow ToRow(GeneratedStatement s) => new(s.Id.Value, s.MerchantId.Value, s.PartyId.Value, s.PeriodFrom.Value, s.PeriodTo.Value,
        s.DisplayMode.ToString(), s.ConsolidationCurrency?.ToString(), DomainJson.Serialize(s.Snapshot), s.LastTransactionIdIncluded?.Value,
        s.IncludedTransactionCount, s.PdfStorageKey, s.ExcelStorageKey, s.Status.ToString(), s.GeneratedAt, s.GeneratedBy.Value, s.DeliveredAt);

    public static GeneratedStatement FromRow(StatementRow r) => GeneratedStatement.Restore(new StatementId(r.Id), new MerchantId(r.MerchantId),
        new PartyId(r.PartyId), new BusinessDate(r.PeriodFrom), new BusinessDate(r.PeriodTo), E<StatementDisplayMode>(r.DisplayMode),
        r.ConsolidationCurrency is null ? null : E<CurrencyCode>(r.ConsolidationCurrency), DomainJson.Deserialize<StatementSnapshot>(r.SnapshotJson),
        r.LastTransactionIdIncluded is { } l ? new TransactionId(l) : null, r.IncludedTransactionCount, r.PdfStorageKey, r.XlsxStorageKey,
        E<StatementStatus>(r.Status), r.GeneratedAt, new UserId(r.GeneratedBy), r.DeliveredAt);
}
