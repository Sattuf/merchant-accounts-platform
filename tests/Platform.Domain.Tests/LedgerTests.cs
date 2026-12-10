using Platform.Domain.Ledger;
using Platform.Domain.SharedKernel;

namespace Platform.Domain.Tests;

public class LedgerTests
{
    [Fact]
    public void INV_C02_TransactionAmountMustBePositive()
    {
        var book = new Book();
        F.Throws("C02.NonPositiveAmount", () => book.Draft(TransactionType.CreditSale, F.Usd(0)));
    }

    [Fact]
    public void INV_C04_UnspecifiedSypCannotBePosted()
    {
        var book = new Book();
        var draft = book.Draft(TransactionType.CreditSale, new Money(5000, CurrencyCode.SYP_UNSPECIFIED));
        F.Throws("C04.UnspecifiedSyp", () => book.PostExisting(draft));
        Assert.True(draft.IsDraft);

        draft.UpdateDraft(F.SypOld(5000), null, F.Today, null);
        book.PostExisting(draft);
        Assert.Equal(TransactionStatus.Posted, draft.Status);
    }

    [Fact]
    public void INV_L01_PartyAndSupportingDocumentBelongToSameMerchant()
    {
        var book = new Book();
        var otherMerchant = F.Merchant("تاجر آخر");
        F.Throws("L01.PartyOfOtherMerchant", () => AccountTransaction.CreateDraft(otherMerchant.Id,
            new NewTransaction(book.Party, TransactionType.CreditSale, null, F.Usd(1), F.Today, F.Key()), F.Accountant, F.Now));

        var draft = book.Draft(TransactionType.CreditSale, F.Usd(10));
        F.Throws("L01.DocumentOfOtherMerchant", () => draft.AttachSupportingDocument(DocumentId.New(), otherMerchant.Id));
        F.Throws("L01.DocumentOfOtherMerchant", () => draft.AttachSupportingDocument(DocumentId.New(), null));
        var doc = DocumentId.New();
        draft.AttachSupportingDocument(doc, book.Merchant.Id);
        draft.AttachSupportingDocument(doc, book.Merchant.Id);
        Assert.Single(draft.SupportingDocuments);
    }

    [Theory]
    [InlineData(TransactionType.CreditSale, EntryDirection.Credit)]
    [InlineData(TransactionType.CreditPurchase, EntryDirection.Debit)]
    [InlineData(TransactionType.PaymentReceived, EntryDirection.Debit)]
    [InlineData(TransactionType.PaymentMade, EntryDirection.Credit)]
    [InlineData(TransactionType.SalesReturn, EntryDirection.Debit)]
    [InlineData(TransactionType.PurchaseReturn, EntryDirection.Credit)]
    public void INV_L02_DirectionMustMatchType(TransactionType type, EntryDirection wrong) =>
        F.Throws("L02.DirectionMismatch", () => new Book().Draft(type, F.Usd(1), direction: wrong));

    [Fact]
    public void L02_fixed_types_infer_direction_and_chosen_types_require_it()
    {
        var book = new Book();
        Assert.Equal(EntryDirection.Debit, book.Draft(TransactionType.CreditSale, F.Usd(1)).Direction);
        Assert.Equal(EntryDirection.Credit, book.Draft(TransactionType.PaymentReceived, F.Usd(1)).Direction);
        F.Throws("L02.DirectionRequired", () => book.Draft(TransactionType.OpeningBalance, F.Usd(1)));
        F.Throws("L02.AdjustmentNeedsDescription", () => book.Draft(TransactionType.Adjustment, F.Usd(1), direction: EntryDirection.Credit));
        Assert.Equal("خصم", book.Draft(TransactionType.Adjustment, F.Usd(1), direction: EntryDirection.Credit, description: "خصم").Description);
        F.Throws("TX.SystemOnlyType", () => book.Draft(TransactionType.ConversionLeg, F.Usd(1), direction: EntryDirection.Debit));
        F.Throws("TX.SystemOnlyType", () => book.Draft(TransactionType.Reversal, F.Usd(1), direction: EntryDirection.Debit));
    }

    [Fact]
    public void INV_L03_PostedIsImmutable()
    {
        var book = new Book();
        var draft = book.Draft(TransactionType.CreditSale, F.Usd(100));
        draft.UpdateDraft(F.Usd(120), null, F.Day(9), "تعديل مسموح");
        Assert.Equal(F.Usd(120), draft.Amount);

        book.PostExisting(draft);
        F.Throws("L03.PostedIsImmutable", () => draft.UpdateDraft(F.Usd(1), null, F.Today, null));
        F.Throws("L03.PostedIsImmutable", () => draft.AttachSupportingDocument(DocumentId.New(), book.Merchant.Id));
        F.Throws("L03.PostedIsImmutable", draft.EnsureDeletable);
        F.Throws("L03.PostedIsImmutable", () => draft.Post(F.Accountant, F.Now, F.Today, book.All));
        Assert.Equal(F.Usd(120), draft.Amount);
        Assert.Contains(draft.DomainEvents, e => e is TransactionPosted);
    }

    [Fact]
    public void INV_L04_ReversedOnceAndReversalNotReversible()
    {
        var book = new Book();
        var sale = book.Post(TransactionType.CreditSale, F.Usd(100), F.Day(1));
        var reversal = book.Reverse(sale);

        Assert.Equal(TransactionStatus.Reversed, sale.Status);
        Assert.Equal(reversal.Id, sale.ReversedById);
        Assert.Equal(sale.Id, reversal.ReversalOfId);
        Assert.Equal(EntryDirection.Credit, reversal.Direction);
        Assert.Equal(TransactionStatus.Posted, reversal.Status);
        Assert.Equal(F.Today, reversal.TransactionDate);   // today, not the original date
        Assert.Equal(0m, book.Balance(CurrencyCode.USD));

        F.Throws("L04.AlreadyReversed", () => book.Reverse(sale));
        F.Throws("L04.ReversalCannotBeReversed", () => book.Reverse(reversal));
        F.Throws("L04.NotPosted", () => book.Reverse(book.Draft(TransactionType.CreditSale, F.Usd(1))));
        F.Throws("REV.ReasonRequired", () => book.Reverse(book.Post(TransactionType.CreditSale, F.Usd(1)), " "));
    }

    [Fact]
    public void Reversal_of_future_dated_transaction_is_not_dated_before_it()
    {
        var book = new Book();
        var sale = book.Post(TransactionType.CreditSale, F.Usd(10), F.Day(20));
        Assert.Equal(F.Day(20), book.Reverse(sale).TransactionDate);
    }

    [Fact]
    public void INV_L07_ExtractedEntryPostedOnce_TransactionCarriesSource()
    {
        var book = new Book();
        var source = ExtractedEntryId.New();
        var tx = book.Draft(TransactionType.CreditSale, F.Usd(10), source: source);
        Assert.Equal(TransactionOrigin.Extraction, tx.Origin);
        Assert.Equal(source, tx.SourceExtractedEntryId);
        // The entry-side guard (MarkEntryPosted twice) is tested in ExtractionTests; the DB enforces a unique source id.
    }

    [Fact]
    public void INV_L08_SameIdempotencyKeyReplaysFirstResult()
    {
        var book = new Book();
        var key = F.Key();
        var request = new NewTransaction(book.Party, TransactionType.CreditSale, null, F.Usd(50), F.Today, key);
        var first = AccountTransaction.CreateDraft(book.Merchant.Id, request, F.Accountant, F.Now);
        book.PostExisting(first);

        var existing = book.All.SingleOrDefault(t => t.IdempotencyKey == key);
        var replay = IdempotencyGuard.Replay(existing, t => t.MatchesRequest(request));
        Assert.Same(first, replay);
        Assert.Single(book.All);

        var different = request with { Amount = F.Usd(51) };
        F.Throws("L08.KeyReusedWithDifferentRequest", () => IdempotencyGuard.Replay(existing, t => t.MatchesRequest(different)));
        Assert.Null(IdempotencyGuard.Replay<AccountTransaction>(null, _ => true));
    }

    [Fact]
    public void INV_L09_NothingBeforeOpeningBalance_OneOpeningPerPartyAndCurrency()
    {
        var book = new Book();
        book.Post(TransactionType.OpeningBalance, F.Usd(500), F.Day(1), EntryDirection.Debit);

        F.Throws("L09.TransactionBeforeOpeningBalance", () => book.Post(TransactionType.CreditSale, F.Usd(10), F.Day(30, 11)));
        F.Throws("L09.DuplicateOpeningBalance", () => book.Post(TransactionType.OpeningBalance, F.Usd(1), F.Day(1), EntryDirection.Debit));

        book.Post(TransactionType.OpeningBalance, F.Try(100), F.Day(30, 11), EntryDirection.Credit); // another currency is fine
        book.Post(TransactionType.CreditSale, F.Usd(10), F.Day(1));                                  // same day is fine
        Assert.Equal(510m, book.Balance(CurrencyCode.USD));
        Assert.Equal(-100m, book.Balance(CurrencyCode.TRY));
    }

    [Fact]
    public void L09_opening_balance_cannot_follow_older_transactions_or_be_in_the_future()
    {
        var book = new Book();
        book.Post(TransactionType.CreditSale, F.Usd(10), F.Day(5));
        F.Throws("L09.TransactionBeforeOpeningBalance", () => book.Post(TransactionType.OpeningBalance, F.Usd(1), F.Day(6), EntryDirection.Debit));
        F.Throws("L09.FutureOpeningBalance", () => new Book().Post(TransactionType.OpeningBalance, F.Usd(1), F.Day(11), EntryDirection.Debit));
    }

    [Fact]
    public void L09_reversed_opening_balance_can_be_replaced_by_a_corrected_one()
    {
        var book = new Book();
        var wrong = book.Post(TransactionType.OpeningBalance, F.Usd(500), F.Day(1), EntryDirection.Debit);
        book.Reverse(wrong, "رقم خاطئ من الدفتر");
        book.Post(TransactionType.OpeningBalance, F.Usd(550), F.Day(2), EntryDirection.Debit);
        Assert.Equal(550m, book.Balance(CurrencyCode.USD));
    }

    [Fact]
    public void Balance_ignores_drafts_and_other_parties()
    {
        var book = new Book();
        book.Post(TransactionType.CreditSale, F.Usd(100));
        book.All.Add(book.Draft(TransactionType.CreditSale, F.Usd(999)));
        var other = new Book("سامر");
        other.Post(TransactionType.CreditSale, F.Usd(7));
        Assert.Equal(100m, BalanceCalculator.BalanceOf(book.Party.Id, CurrencyCode.USD, book.All.Concat(other.All), F.Today).Value);
    }
}
