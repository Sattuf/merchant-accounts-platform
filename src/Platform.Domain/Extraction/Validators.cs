using Platform.Domain.SharedKernel;

namespace Platform.Domain.Extraction;

public sealed record LedgerLineInput(ExtractedEntryId EntryId, EntryDirection Direction, Money Amount, decimal? WrittenBalance);

public sealed record WrittenBalanceDiscrepancy(ExtractedEntryId EntryId, decimal Written, decimal Computed)
{
    public decimal Difference => Written - Computed;
}

/// <summary>
/// Compares the balance written on a ledger page with the computed running balance. A warning only: it never corrects anything.
/// After each written balance the running total resyncs to it, so one mistake on paper is reported once, not on every later line.
/// Sign convention: positive = on the party (Debit).
/// </summary>
public static class WrittenBalanceChecker
{
    public static IReadOnlyList<WrittenBalanceDiscrepancy> Check(SignedBalance startingBalance, IEnumerable<LedgerLineInput> lines)
    {
        var running = startingBalance;
        var discrepancies = new List<WrittenBalanceDiscrepancy>();
        foreach (var line in lines)
        {
            running = running.Apply(line.Direction, line.Amount);
            if (line.WrittenBalance is not { } written) continue;
            if (written != running.Value) discrepancies.Add(new WrittenBalanceDiscrepancy(line.EntryId, written, running.Value));
            running = running with { Value = written };
        }
        return discrepancies;
    }
}

public enum InvoiceIssueKind
{
    LineTotalMismatch = 1,
    InvoiceTotalMismatch = 2,
}

public sealed record InvoiceIssue(InvoiceIssueKind Kind, int? ItemIndex, decimal Expected, decimal Written);

/// <summary>quantity × unit price = line total, and Σ line totals = written invoice total.</summary>
public static class InvoiceArithmeticValidator
{
    public static IReadOnlyList<InvoiceIssue> Validate(IReadOnlyList<ExtractedInvoiceItem> items, decimal? writtenTotal, decimal tolerance = 0.01m)
    {
        Guard.Against(tolerance < 0, "INV.Tolerance", "Tolerance cannot be negative.");
        var issues = new List<InvoiceIssue>();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item is { Quantity: { } q, UnitPrice: { } p, LineTotal: { } total } && Math.Abs(q * p - total) > tolerance)
            {
                issues.Add(new InvoiceIssue(InvoiceIssueKind.LineTotalMismatch, i, q * p, total));
            }
        }
        if (writtenTotal is { } invoiceTotal)
        {
            var sum = items.Sum(item => item.LineTotal ?? (item.Quantity * item.UnitPrice) ?? 0m);
            if (Math.Abs(sum - invoiceTotal) > tolerance)
            {
                issues.Add(new InvoiceIssue(InvoiceIssueKind.InvoiceTotalMismatch, null, sum, invoiceTotal));
            }
        }
        return issues;
    }
}
