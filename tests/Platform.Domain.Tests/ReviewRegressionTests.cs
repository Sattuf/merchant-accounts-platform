using Platform.Domain.Currency;
using Platform.Domain.Documents;
using Platform.Domain.Extraction;
using Platform.Domain.Ledger;
using Platform.Domain.SharedKernel;
using Platform.Domain.Statements;
using Platform.Domain.Tenancy;

namespace Platform.Domain.Tests;

/// <summary>Regression tests for the findings of the review round (docs/05-review.md).</summary>
public class ReviewRegressionTests
{
    // ───── R1: conversion legs cannot be edited outside their conversion ─────
    [Fact]
    public void R1_conversion_legs_are_locked()
    {
        var book = new Book();
        var conversion = book.Convert(F.Try(3_410), CurrencyCode.USD, EntryDirection.Credit, F.Rate(F.UsdTry, 34.10m), post: false);
        F.Throws("L05.LegManagedByConversion", () => conversion.TargetLeg.UpdateDraft(F.Usd(1_000), EntryDirection.Credit, F.Today, null));
        F.Throws("L05.LegManagedByConversion", () => conversion.TargetLeg.AttachSupportingDocument(DocumentId.New(), book.Merchant.Id));
        F.Throws("L05.LegManagedByConversion", conversion.SourceLeg.EnsureDeletable);
        book.PostConversion(conversion);
        Assert.Equal(F.Usd(100), conversion.TargetLeg.Amount);
    }

    // ───── R2: payment / conversion consistency ─────
    [Fact]
    public void R2_payment_with_only_a_draft_conversion_can_be_reversed_and_the_draft_can_no_longer_post()
    {
        var book = new Book();
        var payment = book.Post(TransactionType.PaymentReceived, F.Try(3_410));
        var draft = book.Convert(F.Try(3_410), CurrencyCode.USD, EntryDirection.Credit, F.Rate(F.UsdTry, 34.10m), payment: payment, post: false);
        book.Reverse(payment, conversions: [draft]);
        F.Throws("CONV.PaymentNotPosted", () => book.PostConversion(draft));
    }

    [Fact]
    public void R2_conversion_source_must_fit_currency_decimals() =>
        F.Throws("MONEY.TooPreciseForCurrency",
            () => new Book().Convert(F.Usd(10.0049m), CurrencyCode.TRY, EntryDirection.Debit, F.Rate(F.UsdTry, 34m)));

    [Fact]
    public void R2_conversion_cannot_post_after_its_payment_was_reversed_even_if_omitted()
    {
        var book = new Book();
        var payment = book.Post(TransactionType.PaymentReceived, F.Try(3_410));
        var draft = book.Convert(F.Try(3_410), CurrencyCode.USD, EntryDirection.Credit, F.Rate(F.UsdTry, 34.10m), payment: payment, post: false);
        book.Reverse(payment, conversions: []);   // application forgot to pass the draft
        F.Throws("CONV.PaymentNotPosted", () => book.PostConversion(draft));
        Assert.All(draft.Legs, l => Assert.True(l.IsDraft));
    }

    [Fact]
    public void R2_a_payment_is_settled_by_one_active_conversion_and_not_before_it_was_paid()
    {
        var book = new Book();
        var payment = book.Post(TransactionType.PaymentReceived, F.Try(3_410));
        var rate = F.Rate(F.UsdTry, 34.10m);
        book.Convert(F.Try(3_410), CurrencyCode.USD, EntryDirection.Credit, rate, payment: payment);
        F.Throws("CONV.PaymentAlreadySettled", () => book.Convert(F.Try(3_410), CurrencyCode.USD, EntryDirection.Credit, rate, payment: payment));

        var later = book.Post(TransactionType.PaymentReceived, F.Try(10), F.Day(10));
        F.Throws("CONV.BeforePayment", () => CurrencyConversion.Create(book.Merchant.Id,
            new NewConversion(book.Party, F.Try(10), CurrencyCode.USD, ConversionKind.Market, EntryDirection.Credit, F.Day(9), F.Key(), rate, later),
            CurrencyRegistry.Default, F.Accountant, F.Now));
    }

    // ───── R3: extraction approval / posting ─────
    private static readonly DocumentId Doc = DocumentId.New();

    private static (Book Book, ExtractionRecord Record, ExtractedEntry Entry) ApprovedEntry(bool approve = true)
    {
        var book = new Book();
        var entry = new ExtractedEntry("أحمد", new PageReference(Doc, 1),
        [
            new ExtractedField(FieldPaths.Amount, "100"), new ExtractedField(FieldPaths.Currency, "USD"),
            new ExtractedField(FieldPaths.Direction, "Debit"), new ExtractedField(FieldPaths.Type, "CreditSale"),
            new ExtractedField(FieldPaths.Date, "2026-12-09"),
        ]);
        var record = ExtractionRecord.CreateNext(Doc, book.Merchant.Id, ProcessingRunId.New(), null, [entry], [], F.Now);
        entry.ConfirmParty(book.Party.Id, F.Accountant, F.Now);
        foreach (var path in new[] { FieldPaths.Amount, FieldPaths.Currency, FieldPaths.Direction })
            entry.ConfirmField(path, F.Accountant, F.Now);
        if (approve) record.ApproveEntry(entry.Id, F.Accountant, F.Now);
        return (book, record, entry);
    }

    [Fact]
    public void R3_rematching_a_party_resets_its_confirmation()
    {
        var (_, record, entry) = ApprovedEntry(approve: false);
        entry.ApplyMatchCandidates([PartyId.New()]);
        Assert.False(entry.Fields[FieldPaths.Party].IsConfirmed);
        F.Throws("X04.HighRiskFieldUnconfirmed", () => record.ApproveEntry(entry.Id, F.Accountant, F.Now));
    }

    [Fact]
    public void R3_entry_is_marked_posted_only_by_a_posted_transaction_with_the_approved_values()
    {
        var (book, record, entry) = ApprovedEntry();
        var wrong = book.Draft(TransactionType.CreditSale, F.Usd(999), F.Day(9), source: entry.Id);
        F.Throws("TX.ExtractionDraftLocked", () => wrong.UpdateDraft(F.Usd(100), null, F.Day(9), null));
        F.Throws("L07.TransactionNotPosted", () => record.MarkEntryPosted(entry.Id, wrong));
        book.PostExisting(wrong);
        F.Throws("X04.TransactionDiffersFromApproval", () => record.MarkEntryPosted(entry.Id, wrong));
        Assert.Null(entry.PostedTransactionId);
    }

    [Fact]
    public void R3_default_user_id_is_rejected_as_actor()
    {
        var (book, record, _) = ApprovedEntry();
        F.Throws("ID.Empty", () => record.CreateEntryFromObservation(ObservationId.New(), default));
        var draft = book.Draft(TransactionType.CreditSale, F.Usd(1));
        F.Throws("ID.Empty", () => draft.Post(default, F.Now, F.Today, book.All));
        F.Throws("ID.Empty", () => AccountTransaction.CreateDraft(book.Merchant.Id,
            new NewTransaction(book.Party, TransactionType.CreditSale, null, F.Usd(1), F.Today, F.Key()), default, F.Now));
    }

    // ───── R4: amounts respect currency decimals; collections are not mutable by cast ─────
    [Fact]
    public void R4_amount_must_fit_currency_decimals()
    {
        var book = new Book();
        F.Throws("MONEY.TooPreciseForCurrency", () => book.Draft(TransactionType.CreditSale, F.Usd(10.005m)));
        F.Throws("MONEY.TooPreciseForCurrency", () => book.Draft(TransactionType.CreditSale, F.SypOld(1.5m)));
        Assert.Equal(F.Syp(1.5m), book.Draft(TransactionType.CreditSale, F.Syp(1.5m)).Amount);
    }

    [Fact]
    public void R4_exposed_collections_cannot_be_cast_back_and_mutated()
    {
        var book = new Book();
        var tx = book.Post(TransactionType.CreditSale, F.Usd(1));
        Assert.IsNotType<List<TransactionLine>>(tx.Lines);
        Assert.IsNotType<List<DocumentId>>(tx.SupportingDocuments);
        var (_, record, entry) = ApprovedEntry();
        Assert.IsNotType<Dictionary<string, ExtractedField>>(entry.Fields);
        Assert.IsNotType<List<ExtractedEntry>>(record.Entries);
    }

    // ───── Test-quality gaps ─────
    public static TheoryData<string> ChangedFields() => ["party", "type", "direction", "amount", "date", "source"];

    [Theory]
    [MemberData(nameof(ChangedFields))]
    public void L08_any_changed_field_with_the_same_key_is_a_conflict(string field)
    {
        var book = new Book();
        var request = new NewTransaction(book.Party, TransactionType.Adjustment, EntryDirection.Debit, F.Usd(50), F.Today, F.Key(), "تسوية");
        var first = AccountTransaction.CreateDraft(book.Merchant.Id, request, F.Accountant, F.Now);
        var changed = field switch
        {
            "party" => request with { Party = F.Party(book.Merchant, "سامر") },
            "type" => request with { Type = TransactionType.OpeningBalance },
            "direction" => request with { Direction = EntryDirection.Credit },
            "amount" => request with { Amount = F.Usd(51) },
            "date" => request with { Date = F.Day(9) },
            _ => request with { SourceExtractedEntryId = ExtractedEntryId.New() },
        };
        Assert.Same(first, IdempotencyGuard.Replay(first, t => t.MatchesRequest(request)));
        F.Throws("L08.KeyReusedWithDifferentRequest", () => IdempotencyGuard.Replay(first, t => t.MatchesRequest(changed)));
    }

    [Fact]
    public void Consolidation_into_SYP_redenominates_old_syp_without_a_market_rate()
    {
        var book = new Book();
        book.Post(TransactionType.CreditSale, F.SypOld(1_200_000), F.Day(1));
        book.Post(TransactionType.CreditSale, F.Syp(50), F.Day(2));
        var statement = GeneratedStatement.Generate(book.Merchant.Id, book.Party, F.Day(1), F.Day(31), StatementDisplayMode.Consolidated,
            book.All, new ConsolidationRequest(CurrencyCode.SYP, new Dictionary<CurrencyCode, RateSnapshot>()),
            CurrencyRegistry.Default, F.Accountant, F.Now);
        var consolidated = statement.Snapshot.Consolidated!;
        Assert.Equal(12_050m, consolidated.Total);
        Assert.Null(consolidated.Lines.Single(l => l.Currency == CurrencyCode.SYP_OLD).Rate);
        F.Throws("STMT.InvalidDisplayCurrency", () => GeneratedStatement.Generate(book.Merchant.Id, book.Party, F.Day(1), F.Day(31),
            StatementDisplayMode.Consolidated, book.All, new ConsolidationRequest(CurrencyCode.SYP_OLD, new Dictionary<CurrencyCode, RateSnapshot>()),
            CurrencyRegistry.Default, F.Accountant, F.Now));
    }

    [Fact]
    public void Reversal_dated_today_does_not_change_an_earlier_period()
    {
        var book = new Book();
        var sale = book.Post(TransactionType.CreditSale, F.Usd(100), F.Day(3));
        GeneratedStatement Period(BusinessDate to) => GeneratedStatement.Generate(book.Merchant.Id, book.Party, F.Day(1), to,
            StatementDisplayMode.PerCurrency, book.All, null, CurrencyRegistry.Default, F.Accountant, F.Now);
        var sent = Period(F.Day(5));
        book.Reverse(sale);   // dated 10/12

        Assert.False(sent.IsStale(book.All));
        Assert.Equal(100m, Period(F.Day(5)).Snapshot.Sections.Single().ClosingBalance);
        Assert.Equal(0m, Period(F.Day(31)).Snapshot.Sections.Single().ClosingBalance);
    }

    [Fact]
    public void Period_boundaries_only_day_before_goes_to_opening()
    {
        var book = new Book();
        book.Post(TransactionType.CreditSale, F.Usd(1), F.Day(4));
        book.Post(TransactionType.CreditSale, F.Usd(10), F.Day(5));
        book.Post(TransactionType.CreditSale, F.Usd(100), F.Day(8));
        book.Post(TransactionType.CreditSale, F.Usd(1_000), F.Day(9));
        book.All.Add(book.Draft(TransactionType.CreditSale, F.Usd(5_000), F.Day(6)));

        var usd = BalanceCalculator.Calculate(book.Party.Id, book.All, F.Day(5), F.Day(8)).For(CurrencyCode.USD)!;
        Assert.Equal(1m, usd.Opening.Value);
        Assert.Equal([10m, 100m], usd.Movements.Select(m => m.Amount.Amount));
        Assert.Equal(111m, usd.Closing.Value);
    }

    [Fact]
    public void Same_day_movements_are_ordered_by_posting_time()
    {
        var book = new Book();
        var later = book.Draft(TransactionType.CreditSale, F.Usd(10));
        var earlier = book.Draft(TransactionType.PaymentReceived, F.Usd(4));
        earlier.Post(F.Accountant, F.Now, F.Today, book.All);
        later.Post(F.Accountant, F.Now.AddMinutes(5), F.Today, book.All);
        book.All.AddRange([later, earlier]);

        var movements = BalanceCalculator.Calculate(book.Party.Id, book.All, null, F.Today).For(CurrencyCode.USD)!.Movements;
        Assert.Equal([earlier.Id, later.Id], movements.Select(m => m.TransactionId));
        Assert.Equal([-4m, 6m], movements.Select(m => m.RunningBalance.Value));
    }

    [Fact]
    public void Money_and_rate_limits()
    {
        _ = new Money(Money.MaxAmount, CurrencyCode.USD);
        F.Throws("MONEY.TooLarge", () => _ = new Money(Money.MaxAmount, CurrencyCode.USD) + new Money(1, CurrencyCode.USD));
        F.Throws("RATE.TooPrecise", () => ExchangeRateQuote.Enter(F.UsdTry, 34.000000001m, 35m, F.Now, F.Accountant, F.Now));
        _ = ExchangeRateQuote.Enter(F.UsdTry, 34.00000001m, 35m, F.Now, F.Accountant, F.Now);
        F.Throws("C03.InvalidRate", () => RateSnapshot.Override(F.UsdTry, 0m, RatePolicy.Manual, F.Now));
        F.Throws("CUR.InvalidDecimals", () => _ = new CurrencyRegistry(5));
        F.Throws("RATE.CrossInput", () => RateResolver.DeriveCross(
            ExchangeRateQuote.Enter(F.UsdSyp, 1, 2, F.Now, F.Accountant, F.Now).ToMarketQuote(),
            ExchangeRateQuote.Enter(F.UsdSyp, 1, 2, F.Now, F.Accountant, F.Now).ToMarketQuote()));
    }

    [Fact]
    public void Transaction_lines_validate()
    {
        F.Throws("LINE.DescriptionRequired", () => _ = new TransactionLine(" "));
        F.Throws("LINE.Negative", () => _ = new TransactionLine("قماش", quantity: -1));
        var line = new TransactionLine("قماش", 3, " متر ", 10m, 30m);
        Assert.Equal("متر", line.Unit);
        var book = new Book();
        var tx = AccountTransaction.CreateDraft(book.Merchant.Id,
            new NewTransaction(book.Party, TransactionType.CreditSale, null, F.Usd(30), F.Today, F.Key(), Lines: [line]), F.Accountant, F.Now);
        Assert.Single(tx.Lines);
    }

    [Fact]
    public void Document_methods_follow_the_state_machine()
    {
        var doc = DocumentTests.NewDocument();
        F.Throws("DOC.NoDuplicateFlag", () => doc.ResolveDuplicate(false, F.Now));
        F.Throws("DOC.SelfDuplicate", () => doc.FlagDuplicate(doc.Id, F.Now));
        doc.AssignTo(F.Merchant().Id, F.Now);
        doc.StartProcessing(F.Now);
        doc.ProcessingFailed(F.Now);
        doc.StartProcessing(F.Now);                    // retry
        doc.ProcessingSucceeded(F.Now);
        doc.StartReview(F.Now);
        doc.PauseReview(F.Now);
        doc.StartReview(F.Now);
        F.Throws("DOC.ReasonRequired", () => doc.Reject("", F.Now));
        doc.Reject("صورة غير مقروءة", F.Now);
        Assert.Equal(DocumentStatus.Rejected, doc.Status);
        F.Throws("X07.InvalidTransition", () => doc.Cancel("x", F.Now));
        F.Throws("DOC.EmptyFile", () => _ = new OriginalFile("k", "image/png", 0, new Sha256Hash(new string('b', 64)), "f.png"));
    }
}
