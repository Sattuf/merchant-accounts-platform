using System.Globalization;
using Platform.Domain.Currency;
using Platform.Domain.Documents;
using Platform.Domain.Extraction;
using Platform.Domain.Ledger;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;
using Platform.Domain.Statements;
using Platform.Domain.Tenancy;

namespace Platform.Application;

// Read models returned to the API. Money amounts and rates are strings (exact decimals; JSON numbers lose precision in browsers).

public sealed record MerchantView(Guid Id, string Name, string DefaultRatePolicy, string ByDirectionOnReceive, string ByDirectionOnPay,
    string DefaultStatementDisplayMode, DateTimeOffset CreatedAt, int PartyCount);

public sealed record BalanceView(string Currency, string Balance, string Side);

public sealed record PartySummaryView(Guid Id, string DisplayName, bool IsCustomer, bool IsSupplier, string? RatePolicy,
    string EffectiveRatePolicy, string? StatementDisplayMode, IReadOnlyList<string> Aliases, IReadOnlyList<BalanceView> Balances);

public sealed record TransactionLineView(string Description, string? Quantity, string? Unit, string? UnitPrice, string? Total);

public sealed record TransactionView(Guid Id, Guid PartyId, string Type, string Direction, string Amount, string Currency,
    string Date, string? Description, string Status, string Origin, Guid? ConversionId, Guid? ReversalOfId, Guid? ReversedById,
    string? ReversalReason, Guid? SourceExtractedEntryId, IReadOnlyList<Guid> SupportingDocuments, IReadOnlyList<TransactionLineView> Lines,
    DateTimeOffset RecordedAt, DateTimeOffset? PostedAt, string IdempotencyKey);

public sealed record RateSnapshotView(Guid? QuoteId, string Pair, string Policy, string AppliedRate, string? MarketBuy, string? MarketSell,
    bool IsOverride, bool IsDerived, DateTimeOffset QuotedAt);

public sealed record ConversionView(Guid Id, Guid PartyId, string Kind, string SourceAmount, string SourceCurrency, string TargetAmount,
    string TargetCurrency, RateSnapshotView? Rate, Guid? RelatedPaymentId, string Date, string Description, string Status,
    Guid SourceLegId, Guid TargetLegId, DateTimeOffset? PostedAt, DateTimeOffset? ReversedAt);

public sealed record ConversionPreviewView(string Kind, string SourceAmount, string SourceCurrency, string TargetAmount, string TargetCurrency,
    RateSnapshotView? Rate, string EffectivePolicy, string SettlementDirection, bool RateRequired, string? Description);

public sealed record QuoteView(Guid Id, string Pair, string Base, string Quote, string Buy, string Sell, string Mid, DateTimeOffset QuotedAt,
    string Source, DateTimeOffset EnteredAt, Guid? SupersededBy, bool IsDerived);

public sealed record CurrencyBalanceView(string Currency, string Opening, IReadOnlyList<MovementView> Movements, string Closing, string Side);

public sealed record MovementView(Guid TransactionId, string Date, string Type, string Direction, string Amount, string? Description, string RunningBalance);

public sealed record PartyBalancesView(Guid PartyId, string? From, string To, IReadOnlyList<CurrencyBalanceView> Currencies);

public sealed record PartyDetailView(PartySummaryView Party, IReadOnlyList<TransactionView> Transactions, IReadOnlyList<ConversionView> Conversions);

public sealed record StatementLineView(Guid TransactionId, string Date, string Type, string? Description, string Debit, string Credit, string RunningBalance);

public sealed record StatementSectionView(string Currency, string OpeningBalance, IReadOnlyList<StatementLineView> Lines, string ClosingBalance, string Side);

public sealed record ConsolidationLineView(string Currency, string OriginalBalance, RateSnapshotView? Rate, string Equivalent);

public sealed record ConsolidatedView(string Currency, string Total, IReadOnlyList<ConsolidationLineView> Lines, string Disclaimer);

public sealed record StatementSummaryView(Guid Id, Guid PartyId, string PeriodFrom, string PeriodTo, string DisplayMode, string? ConsolidationCurrency,
    string Status, DateTimeOffset GeneratedAt, DateTimeOffset? DeliveredAt, bool HasExcel, int IncludedTransactionCount);

public sealed record StatementView(StatementSummaryView Summary, string MerchantName, string PartyName, IReadOnlyList<StatementSectionView> Sections,
    ConsolidatedView? Consolidated, bool IsStale);

public sealed record DocumentSummaryView(Guid Id, Guid? MerchantId, string Status, bool DuplicateSuspected, Guid? DuplicateOf, string FileName,
    string MimeType, long SizeBytes, string Sha256, string Category, string? DocumentDate, DateTimeOffset ReceivedAt, string? ClosingReason,
    IReadOnlyList<string> AllowedTransitions);

public sealed record FieldView(string Path, string? ExtractedValue, string? CorrectedValue, string? ApprovedValue, string? EffectiveValue,
    string RiskLevel, bool IsConfirmed, decimal? Confidence, DateTimeOffset? ReviewedAt);

public sealed record EntryView(Guid Id, string? PartyNameRaw, Guid? MatchedPartyId, IReadOnlyList<Guid> MatchCandidates, string? WrittenBalance,
    int PageNumber, int? LineNumber, IReadOnlyList<FieldView> Fields, string Resolution, string? ResolutionReason, Guid? PostedTransactionId,
    IReadOnlyList<string> MissingConfirmations);

public sealed record ObservationView(Guid Id, string Text, string? ProbableMeaning, string? Amount, string? Currency, int PageNumber);

public sealed record ExtractionView(Guid Id, int Version, DateTimeOffset CreatedAt, IReadOnlyList<EntryView> Entries, IReadOnlyList<ObservationView> Observations,
    int UnresolvedCount, IReadOnlyList<BalanceWarningView> BalanceWarnings);

public sealed record BalanceWarningView(Guid EntryId, string Written, string Computed, string Difference);

/// <summary>Provider is the reader that produced the result (or the providers tried); Stages lists each attempt, failures with their reason.</summary>
public sealed record ProcessingRunView(Guid Id, string PipelineVersion, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, bool? Succeeded,
    string? Provider, string? Model, IReadOnlyList<ProcessingStageView> Stages);

public sealed record ProcessingStageView(string Stage, bool Succeeded, string? Error);

public sealed record DocumentDetailView(DocumentSummaryView Document, ExtractionView? Extraction, IReadOnlyList<ProcessingRunView> Runs,
    IReadOnlyList<Guid> PostedTransactions);

public sealed record AuditView(Guid Id, Guid? MerchantId, string EventType, Guid AggregateId, string Payload, DateTimeOffset OccurredAt, Guid? Actor);

public static class Formats
{
    public const string DateFormat = "yyyy-MM-dd";

    public static string Amount(decimal value, CurrencyCode currency, CurrencyRegistry registry) =>
        value.ToString("F" + registry.Decimals(currency), CultureInfo.InvariantCulture);

    public static string Rate(decimal value) => value.ToString("0.00######", CultureInfo.InvariantCulture);

    public static string Date(BusinessDate date) => date.Value.ToString(DateFormat, CultureInfo.InvariantCulture);

    public static string Side(decimal balance) => balance > 0 ? "OnParty" : balance < 0 ? "ForParty" : "Settled";

    public static string? Plain(decimal? value) => value?.ToString("0.############", CultureInfo.InvariantCulture);
}

internal static class ViewMapper
{
    public static MerchantView ToView(this Merchant m, int partyCount) =>
        new(m.Id.Value, m.Name, m.Settings.DefaultRatePolicy.ToString(), m.Settings.ByDirection.OnReceive.ToString(),
            m.Settings.ByDirection.OnPay.ToString(), m.Settings.DefaultStatementDisplayMode.ToString(), m.CreatedAt, partyCount);

    public static PartySummaryView ToSummary(this Party p, MerchantSettings settings, IEnumerable<PartyBalanceRow> balances, CurrencyRegistry registry) =>
        new(p.Id.Value, p.DisplayName, p.Roles.HasFlag(PartyRole.Customer), p.Roles.HasFlag(PartyRole.Supplier), p.RatePolicy?.ToString(),
            p.EffectiveRatePolicy(settings).ToString(), p.StatementDisplayMode?.ToString(), p.Aliases.Select(a => a.Alias).ToList(),
            balances.Where(b => b.PartyId == p.Id && b.Balance != 0).OrderBy(b => b.Currency)
                .Select(b => new BalanceView(b.Currency.ToString(), Formats.Amount(Math.Abs(b.Balance), b.Currency, registry), Formats.Side(b.Balance)))
                .ToList());

    public static TransactionView ToView(this AccountTransaction t, CurrencyRegistry registry) =>
        new(t.Id.Value, t.PartyId.Value, t.Type.ToString(), t.Direction.ToString(), Formats.Amount(t.Amount.Amount, t.Amount.Currency, registry),
            t.Amount.Currency.ToString(), Formats.Date(t.TransactionDate), t.Description, t.Status.ToString(), t.Origin.ToString(),
            t.ConversionId?.Value, t.ReversalOfId?.Value, t.ReversedById?.Value, t.ReversalReason, t.SourceExtractedEntryId?.Value,
            t.SupportingDocuments.Select(d => d.Value).ToList(),
            t.Lines.Select(l => new TransactionLineView(l.Description, Formats.Plain(l.Quantity), l.Unit, Formats.Plain(l.UnitPrice), Formats.Plain(l.Total))).ToList(),
            t.RecordedAt, t.PostedAt, t.IdempotencyKey.Value);

    public static RateSnapshotView ToView(this RateSnapshot r) =>
        new(r.QuoteId?.Value, r.Pair.ToString(), r.Policy.ToString(), Formats.Rate(r.AppliedRate),
            r.MarketBuy is { } b ? Formats.Rate(b) : null, r.MarketSell is { } s ? Formats.Rate(s) : null, r.IsOverride, r.IsDerived, r.QuotedAt);

    public static ConversionView ToView(this CurrencyConversion c, CurrencyRegistry registry) =>
        new(c.Id.Value, c.PartyId.Value, c.Kind.ToString(), Formats.Amount(c.Source.Amount, c.Source.Currency, registry), c.Source.Currency.ToString(),
            Formats.Amount(c.Target.Amount, c.Target.Currency, registry), c.Target.Currency.ToString(), c.Rate?.ToView(), c.RelatedPaymentId?.Value,
            Formats.Date(c.Date), c.Description, c.Status.ToString(), c.SourceLeg.Id.Value, c.TargetLeg.Id.Value, c.PostedAt, c.ReversedAt);

    public static QuoteView ToView(this MarketQuote q) =>
        new(q.QuoteId?.Value ?? Guid.Empty, q.Pair.ToString(), q.Pair.Base.ToString(), q.Pair.Quote.ToString(), Formats.Rate(q.Buy), Formats.Rate(q.Sell),
            Formats.Rate(q.Mid), q.QuotedAt, RateSource.DamascusMarket.ToString(), q.QuotedAt, null, q.IsDerived);

    public static QuoteView ToView(this ExchangeRateQuote q) =>
        new(q.Id.Value, q.Pair.ToString(), q.Pair.Base.ToString(), q.Pair.Quote.ToString(), Formats.Rate(q.BuyRate), Formats.Rate(q.SellRate),
            Formats.Rate(q.ToMarketQuote().Mid), q.QuotedAt, q.Source.ToString(), q.EnteredAt, q.SupersededBy?.Value, false);

    public static PartyBalancesView ToView(this PartyBalanceReport report, CurrencyRegistry registry) =>
        new(report.PartyId.Value, report.From is { } f ? Formats.Date(f) : null, Formats.Date(report.To),
            report.Currencies.Select(c => new CurrencyBalanceView(c.Currency.ToString(),
                Formats.Amount(c.Opening.Value, c.Currency, registry),
                c.Movements.Select(m => new MovementView(m.TransactionId.Value, Formats.Date(m.Date), m.Type.ToString(), m.Direction.ToString(),
                    Formats.Amount(m.Amount.Amount, m.Amount.Currency, registry), m.Description,
                    Formats.Amount(m.RunningBalance.Value, c.Currency, registry))).ToList(),
                Formats.Amount(c.Closing.Value, c.Currency, registry), Formats.Side(c.Closing.Value))).ToList());

    public static StatementSummaryView ToSummary(this GeneratedStatement s) =>
        new(s.Id.Value, s.PartyId.Value, Formats.Date(s.PeriodFrom), Formats.Date(s.PeriodTo), s.DisplayMode.ToString(), s.ConsolidationCurrency?.ToString(),
            s.Status.ToString(), s.GeneratedAt, s.DeliveredAt, s.ExcelStorageKey is not null, s.IncludedTransactionCount);

    public static StatementView ToView(this GeneratedStatement s, string merchantName, string partyName, bool isStale, CurrencyRegistry registry) =>
        new(s.ToSummary(), merchantName, partyName,
            s.Snapshot.Sections.Select(sec => new StatementSectionView(sec.Currency.ToString(),
                Formats.Amount(sec.OpeningBalance, sec.Currency, registry),
                sec.Lines.Select(l => new StatementLineView(l.TransactionId.Value, Formats.Date(l.Date), l.Type.ToString(), l.Description,
                    Formats.Amount(l.Debit, sec.Currency, registry), Formats.Amount(l.Credit, sec.Currency, registry),
                    Formats.Amount(l.RunningBalance, sec.Currency, registry))).ToList(),
                Formats.Amount(sec.ClosingBalance, sec.Currency, registry), Formats.Side(sec.ClosingBalance))).ToList(),
            s.Snapshot.Consolidated is { } c
                ? new ConsolidatedView(c.Currency.ToString(), Formats.Amount(c.Total, c.Currency, registry),
                    c.Lines.Select(l => new ConsolidationLineView(l.Currency.ToString(), Formats.Amount(l.OriginalBalance, l.Currency, registry),
                        l.Rate?.ToView(), Formats.Amount(l.Equivalent, c.Currency, registry))).ToList(), c.Disclaimer)
                : null,
            isStale);

    public static DocumentSummaryView ToSummary(this Document d) =>
        new(d.Id.Value, d.MerchantId?.Value, d.Status.ToString(), d.DuplicateSuspected, d.DuplicateOf?.Value, d.OriginalFile.OriginalFileName,
            d.OriginalFile.MimeType, d.OriginalFile.SizeBytes, d.OriginalFile.Sha256.Value, d.Classification.Category.ToString(),
            d.DocumentDate is { } date ? Formats.Date(date) : null, d.ReceivedAt, d.ClosingReason,
            DocumentStateMachine.AllowedFrom(d.Status).Select(s => s.ToString()).ToList());

    public static EntryView ToView(this ExtractedEntry e) =>
        new(e.Id.Value, e.PartyNameRaw, e.MatchedPartyId?.Value, e.MatchCandidates.Select(c => c.Value).ToList(), Formats.Plain(e.WrittenBalance),
            e.PageReference.PageNumber, e.PageReference.LineNumber,
            e.Fields.Values.OrderByDescending(f => f.RiskLevel).ThenBy(f => f.FieldPath, StringComparer.Ordinal)
                .Select(f => new FieldView(f.FieldPath, f.ExtractedValue, f.CorrectedValue, f.ApprovedValue, f.EffectiveValue, f.RiskLevel.ToString(),
                    f.IsConfirmed, f.Confidence?.Value, f.ReviewedAt)).ToList(),
            e.Resolution.ToString(), e.ResolutionReason, e.PostedTransactionId?.Value,
            e.Resolution == EntryResolution.Pending
                ? e.Fields.Values.Where(f => f.RiskLevel == RiskLevel.High && !f.IsConfirmed).Select(f => f.FieldPath).OrderBy(p => p, StringComparer.Ordinal).ToList()
                : []);

    public static ObservationView ToView(this Observation o) =>
        new(o.Id.Value, o.Text, o.ProbableMeaning, Formats.Plain(o.Amount), o.Currency?.ToString(), o.PageReference.PageNumber);

    public static AuditView ToView(this AuditEntry a) =>
        new(a.Id, a.MerchantId?.Value, a.EventType, a.AggregateId, a.Payload, a.OccurredAt, a.Actor?.Value);
}
