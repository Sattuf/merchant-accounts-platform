using Platform.Domain.Currency;
using Platform.Domain.Ledger;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;
using Platform.Domain.Tenancy;

namespace Platform.Domain.Statements;

public enum StatementStatus
{
    Generated = 1,
    Exported = 2,
    Delivered = 3,
    Superseded = 4,
}

public sealed record StatementLine(
    TransactionId TransactionId,
    BusinessDate Date,
    TransactionType Type,
    string? Description,
    decimal Debit,
    decimal Credit,
    decimal RunningBalance);

public sealed record StatementCurrencySection(
    CurrencyCode Currency,
    decimal OpeningBalance,
    IReadOnlyList<StatementLine> Lines,
    decimal ClosingBalance);

public sealed record ConsolidationLine(CurrencyCode Currency, decimal OriginalBalance, RateSnapshot? Rate, decimal Equivalent);

/// <summary>Display-only equivalent (D7). Never writes a transaction.</summary>
public sealed record ConsolidatedEquivalent(CurrencyCode Currency, decimal Total, IReadOnlyList<ConsolidationLine> Lines, string Disclaimer);

public sealed record StatementSnapshot(IReadOnlyList<StatementCurrencySection> Sections, ConsolidatedEquivalent? Consolidated);

/// <summary>Rates to use for a consolidated export: one snapshot per non-display currency (SYP_OLD uses the SYP rate after 100:1).</summary>
public sealed record ConsolidationRequest(CurrencyCode Currency, IReadOnlyDictionary<CurrencyCode, RateSnapshot> Rates);

/// <summary>A frozen snapshot: what was sent stays exactly as it was even if transactions are reversed later.</summary>
public sealed class GeneratedStatement : AggregateRoot<StatementId>
{
    public const string ConsolidationDisclaimer = "معادل تقريبي لا يغيّر الأرصدة المسجلة";

    public MerchantId MerchantId { get; private init; }
    public PartyId PartyId { get; private init; }
    public BusinessDate PeriodFrom { get; private init; }
    public BusinessDate PeriodTo { get; private init; }
    public StatementDisplayMode DisplayMode { get; private init; }
    public CurrencyCode? ConsolidationCurrency { get; private init; }
    public StatementSnapshot Snapshot { get; private init; } = null!;
    public TransactionId? LastTransactionIdIncluded { get; private init; }
    public int IncludedTransactionCount { get; private init; }
    public string? PdfStorageKey { get; private set; }
    public string? ExcelStorageKey { get; private set; }
    public StatementStatus Status { get; private set; }
    public DateTimeOffset GeneratedAt { get; private init; }
    public UserId GeneratedBy { get; private init; }
    public DateTimeOffset? DeliveredAt { get; private set; }

    private GeneratedStatement() { }

    // Persistence only: rebuilds a stored aggregate without raising events. Visible to Platform.Infrastructure.
    internal static GeneratedStatement Restore(StatementId id, MerchantId merchantId, PartyId partyId, BusinessDate from, BusinessDate to,
        StatementDisplayMode mode, CurrencyCode? consolidationCurrency, StatementSnapshot snapshot, TransactionId? lastIncluded,
        int includedCount, string? pdfKey, string? excelKey, StatementStatus status, DateTimeOffset generatedAt, UserId generatedBy,
        DateTimeOffset? deliveredAt) =>
        new()
        {
            Id = id, MerchantId = merchantId, PartyId = partyId, PeriodFrom = from, PeriodTo = to, DisplayMode = mode,
            ConsolidationCurrency = consolidationCurrency, Snapshot = snapshot, LastTransactionIdIncluded = lastIncluded,
            IncludedTransactionCount = includedCount, PdfStorageKey = pdfKey, ExcelStorageKey = excelKey, Status = status,
            GeneratedAt = generatedAt, GeneratedBy = generatedBy, DeliveredAt = deliveredAt,
        };

    public static GeneratedStatement Generate(MerchantId merchantId, Party party, BusinessDate from, BusinessDate to,
        StatementDisplayMode mode, IReadOnlyCollection<AccountTransaction> partyTransactions, ConsolidationRequest? consolidation,
        CurrencyRegistry registry, UserId by, DateTimeOffset now)
    {
        Guard.Against(party.MerchantId != merchantId, "L01.PartyOfOtherMerchant", "The party belongs to another merchant.");
        Guard.Against(from > to, "BAL.InvalidPeriod", "Period start is after period end.");
        Guard.Against(mode == StatementDisplayMode.Consolidated && consolidation is null, "STMT.ConsolidationRequired",
            "A consolidated statement needs a display currency and rates.");
        Guard.Against(mode == StatementDisplayMode.PerCurrency && consolidation is not null, "STMT.ConsolidationNotAllowed",
            "A per-currency statement takes no consolidation rates.");

        var transactions = partyTransactions.Where(t => t.MerchantId == merchantId && t.PartyId == party.Id).ToList();
        var report = BalanceCalculator.Calculate(party.Id, transactions, from, to);
        var sections = report.Currencies.Select(ToSection).ToList().AsReadOnly();
        var consolidated = consolidation is null ? null : Consolidate(report, consolidation, registry);

        var included = transactions.Where(t => t.AffectsBalance && t.TransactionDate <= to).ToList();
        var statement = new GeneratedStatement
        {
            Id = StatementId.New(),
            MerchantId = merchantId,
            PartyId = party.Id,
            PeriodFrom = from,
            PeriodTo = to,
            DisplayMode = mode,
            ConsolidationCurrency = consolidation?.Currency,
            Snapshot = new StatementSnapshot(sections, consolidated),
            LastTransactionIdIncluded = included.Count == 0 ? null : included.Max(t => t.Id),
            IncludedTransactionCount = included.Count,
            Status = StatementStatus.Generated,
            GeneratedAt = Guard.Utc(now),
            GeneratedBy = by,
        };
        statement.Raise(new StatementGenerated(statement.Id, merchantId, party.Id, from, to, mode, statement.GeneratedAt));
        return statement;
    }

    /// <summary>True when posted/reversed transactions within the period changed since generation.</summary>
    public bool IsStale(IEnumerable<AccountTransaction> currentPartyTransactions)
    {
        var included = currentPartyTransactions
            .Where(t => t.MerchantId == MerchantId && t.PartyId == PartyId && t.AffectsBalance && t.TransactionDate <= PeriodTo)
            .ToList();
        var last = included.Count == 0 ? (TransactionId?)null : included.Max(t => t.Id);
        return included.Count != IncludedTransactionCount || last != LastTransactionIdIncluded;
    }

    public void MarkExported(string? pdfStorageKey, string? excelStorageKey)
    {
        Guard.Against(Status is not (StatementStatus.Generated or StatementStatus.Exported), "STMT.InvalidTransition",
            $"Cannot export a {Status} statement.");
        Guard.Against(string.IsNullOrWhiteSpace(pdfStorageKey) && string.IsNullOrWhiteSpace(excelStorageKey), "STMT.NoFiles",
            "At least one exported file is required.");
        PdfStorageKey = pdfStorageKey ?? PdfStorageKey;
        ExcelStorageKey = excelStorageKey ?? ExcelStorageKey;
        Status = StatementStatus.Exported;
    }

    public void MarkDelivered(DateTimeOffset now)
    {
        Guard.Against(Status != StatementStatus.Exported, "STMT.InvalidTransition", "Only an exported statement can be delivered.");
        Status = StatementStatus.Delivered;
        DeliveredAt = Guard.Utc(now);
        Raise(new StatementDelivered(Id, MerchantId, PartyId, DeliveredAt.Value));
    }

    public void MarkSuperseded()
    {
        Guard.Against(Status == StatementStatus.Superseded, "STMT.InvalidTransition", "Already superseded.");
        Status = StatementStatus.Superseded;
    }

    private static StatementCurrencySection ToSection(CurrencyBalanceReport report) =>
        new(report.Currency,
            report.Opening.Value,
            report.Movements.Select(m => new StatementLine(
                m.TransactionId, m.Date, m.Type, m.Description,
                Debit: m.Direction == EntryDirection.Debit ? m.Amount.Amount : 0m,
                Credit: m.Direction == EntryDirection.Credit ? m.Amount.Amount : 0m,
                RunningBalance: m.RunningBalance.Value)).ToList().AsReadOnly(),
            report.Closing.Value);

    private static ConsolidatedEquivalent Consolidate(PartyBalanceReport report, ConsolidationRequest request, CurrencyRegistry registry)
    {
        var display = request.Currency;
        Guard.Against(display is CurrencyCode.SYP_OLD or CurrencyCode.SYP_UNSPECIFIED, "STMT.InvalidDisplayCurrency",
            "Consolidate into USD, TRY or SYP.");

        var lines = new List<ConsolidationLine>();
        foreach (var section in report.Currencies)
        {
            var (direction, amount) = section.Closing.Split();
            if (section.Currency == display || amount.IsZero)
            {
                lines.Add(new ConsolidationLine(section.Currency, section.Closing.Value, null,
                    section.Currency == display ? section.Closing.Value : 0m));
                continue;
            }

            // SYP_OLD is first redenominated to SYP (fixed 100:1), then converted with the SYP rate if needed.
            var working = amount.Currency == CurrencyCode.SYP_OLD
                ? ConversionCalculator.Redenominate(amount, CurrencyCode.SYP, registry)
                : amount;
            RateSnapshot? rate = null;
            if (working.Currency != display)
            {
                Guard.Against(!request.Rates.TryGetValue(working.Currency, out rate), "STMT.RateMissing",
                    $"No consolidation rate for {working.Currency}.");
                working = ConversionCalculator.Convert(working, display, rate!, registry);
            }
            lines.Add(new ConsolidationLine(section.Currency, section.Closing.Value, rate, direction.Sign() * working.Amount));
        }
        return new ConsolidatedEquivalent(display, lines.Sum(l => l.Equivalent), lines.AsReadOnly(), ConsolidationDisclaimer);
    }
}

public sealed record StatementGenerated(StatementId StatementId, MerchantId MerchantId, PartyId PartyId, BusinessDate From, BusinessDate To,
    StatementDisplayMode DisplayMode, DateTimeOffset OccurredAt) : IDomainEvent;

public sealed record StatementDelivered(StatementId StatementId, MerchantId MerchantId, PartyId PartyId, DateTimeOffset OccurredAt) : IDomainEvent;
