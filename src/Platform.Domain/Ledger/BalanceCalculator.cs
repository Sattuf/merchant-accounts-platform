using Platform.Domain.SharedKernel;

namespace Platform.Domain.Ledger;

public sealed record BalanceMovement(
    TransactionId TransactionId,
    BusinessDate Date,
    TransactionType Type,
    EntryDirection Direction,
    Money Amount,
    string? Description,
    SignedBalance RunningBalance);

public sealed record CurrencyBalanceReport(
    CurrencyCode Currency,
    SignedBalance Opening,
    IReadOnlyList<BalanceMovement> Movements,
    SignedBalance Closing);

public sealed record PartyBalanceReport(
    PartyId PartyId,
    BusinessDate? From,
    BusinessDate To,
    IReadOnlyList<CurrencyBalanceReport> Currencies)
{
    public CurrencyBalanceReport? For(CurrencyCode currency) => Currencies.FirstOrDefault(c => c.Currency == currency);
}

/// <summary>Balance = Σ Debit − Σ Credit of posted (and reversed) transactions, per party and per currency. Never a stored fact.</summary>
public static class BalanceCalculator
{
    /// <param name="from">Inclusive period start; null means "from the beginning".</param>
    /// <param name="to">Inclusive period end.</param>
    public static PartyBalanceReport Calculate(PartyId partyId, IEnumerable<AccountTransaction> transactions, BusinessDate? from, BusinessDate to)
    {
        Guard.Against(from is { } f && f > to, "BAL.InvalidPeriod", "Period start is after period end.");

        var relevant = transactions
            .Where(t => t.PartyId == partyId && t.AffectsBalance && t.TransactionDate <= to)
            .ToList();

        var reports = relevant
            .GroupBy(t => t.Amount.Currency)
            .OrderBy(g => g.Key)
            .Select(group =>
            {
                var currency = group.Key;
                var opening = SignedBalance.Zero(currency);
                var running = SignedBalance.Zero(currency);
                var movements = new List<BalanceMovement>();

                foreach (var tx in Order(group))
                {
                    if (from is { } start && tx.TransactionDate < start)
                    {
                        opening = opening.Apply(tx.Direction, tx.Amount);
                        running = opening;
                        continue;
                    }
                    running = running.Apply(tx.Direction, tx.Amount);
                    movements.Add(new BalanceMovement(tx.Id, tx.TransactionDate, tx.Type, tx.Direction, tx.Amount, tx.Description, running));
                }
                return new CurrencyBalanceReport(currency, opening, movements, running);
            })
            .ToList();

        return new PartyBalanceReport(partyId, from, to, reports);
    }

    public static SignedBalance BalanceOf(PartyId partyId, CurrencyCode currency, IEnumerable<AccountTransaction> transactions, BusinessDate asOf) =>
        transactions
            .Where(t => t.PartyId == partyId && t.AffectsBalance && t.Amount.Currency == currency && t.TransactionDate <= asOf)
            .Aggregate(SignedBalance.Zero(currency), (balance, tx) => balance.Apply(tx.Direction, tx.Amount));

    /// <summary>Deterministic order: business date, then posting time, then id (UUID v7 is time ordered).</summary>
    internal static IEnumerable<AccountTransaction> Order(IEnumerable<AccountTransaction> transactions) =>
        transactions
            .OrderBy(t => t.TransactionDate)
            .ThenBy(t => t.PostedAt ?? t.RecordedAt)
            .ThenBy(t => t.Id);
}
