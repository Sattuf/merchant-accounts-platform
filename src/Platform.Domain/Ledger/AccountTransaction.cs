using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;

namespace Platform.Domain.Ledger;

public enum TransactionType
{
    OpeningBalance = 1,
    CreditSale = 2,
    CreditPurchase = 3,
    PaymentReceived = 4,
    PaymentMade = 5,
    SalesReturn = 6,
    PurchaseReturn = 7,
    Adjustment = 8,
    ConversionLeg = 9,
    Reversal = 10,
}

public enum TransactionStatus
{
    Draft = 1,
    Posted = 2,
    Reversed = 3,
}

public enum TransactionOrigin
{
    Manual = 1,
    Extraction = 2,
    Conversion = 3,
    Reversal = 4,
}

public static class TransactionTypeRules
{
    /// <summary>The direction forced by the type (L02), or null when the accountant chooses it.</summary>
    public static EntryDirection? FixedDirection(TransactionType type) => type switch
    {
        TransactionType.CreditSale => EntryDirection.Debit,
        TransactionType.CreditPurchase => EntryDirection.Credit,
        TransactionType.PaymentReceived => EntryDirection.Credit,
        TransactionType.PaymentMade => EntryDirection.Debit,
        TransactionType.SalesReturn => EntryDirection.Credit,
        TransactionType.PurchaseReturn => EntryDirection.Debit,
        _ => null,
    };

    /// <summary>Types that can only be produced internally (by a conversion or a reversal), never drafted directly.</summary>
    public static bool IsSystemOnly(TransactionType type) => type is TransactionType.ConversionLeg or TransactionType.Reversal;
}

/// <summary>Optional invoice-like line: no product catalog in v1.</summary>
public sealed record TransactionLine
{
    public string Description { get; }
    public decimal? Quantity { get; }
    public string? Unit { get; }
    public decimal? UnitPrice { get; }
    public decimal? Total { get; }

    public TransactionLine(string description, decimal? quantity = null, string? unit = null, decimal? unitPrice = null, decimal? total = null)
    {
        Description = Guard.NotBlank(description, "LINE.DescriptionRequired", "Line description is required.");
        Guard.Against(quantity < 0 || unitPrice < 0 || total < 0, "LINE.Negative", "Line values cannot be negative.");
        Quantity = quantity;
        Unit = string.IsNullOrWhiteSpace(unit) ? null : unit.Trim();
        UnitPrice = unitPrice;
        Total = total;
    }
}

/// <summary>Input for drafting a transaction. The party object is passed only to verify ownership (L01); only its id is stored.</summary>
public sealed record NewTransaction(
    Party Party,
    TransactionType Type,
    EntryDirection? Direction,
    Money Amount,
    BusinessDate Date,
    IdempotencyKey IdempotencyKey,
    string? Description = null,
    IReadOnlyList<TransactionLine>? Lines = null,
    ExtractedEntryId? SourceExtractedEntryId = null);

/// <summary>The only record that changes a balance. Posted transactions are immutable (D9, L03).</summary>
public sealed class AccountTransaction : AggregateRoot<TransactionId>
{
    private readonly List<TransactionLine> _lines = [];
    private readonly List<DocumentId> _supportingDocuments = [];

    public MerchantId MerchantId { get; private init; }
    public PartyId PartyId { get; private init; }
    public TransactionType Type { get; private init; }
    public EntryDirection Direction { get; private set; }
    public Money Amount { get; private set; }
    public BusinessDate TransactionDate { get; private set; }
    public string? Description { get; private set; }
    public IReadOnlyList<TransactionLine> Lines => _lines.AsReadOnly();
    public TransactionStatus Status { get; private set; }
    public TransactionOrigin Origin { get; private init; }
    public ExtractedEntryId? SourceExtractedEntryId { get; private init; }
    public ConversionId? ConversionId { get; private init; }
    public TransactionId? ReversalOfId { get; private init; }
    public TransactionId? ReversedById { get; private set; }
    public string? ReversalReason { get; private init; }
    public IReadOnlyList<DocumentId> SupportingDocuments => _supportingDocuments.AsReadOnly();
    public DateTimeOffset RecordedAt { get; private init; }
    public UserId RecordedBy { get; private init; }
    public DateTimeOffset? PostedAt { get; private set; }
    public UserId? PostedBy { get; private set; }
    public IdempotencyKey IdempotencyKey { get; private init; }

    public bool IsDraft => Status == TransactionStatus.Draft;

    /// <summary>Posted or Reversed: counts towards balances (a reversed one is offset by its Reversal).</summary>
    public bool AffectsBalance => Status != TransactionStatus.Draft;

    private AccountTransaction() { }

    /// <summary>A stored row as plain values, for <see cref="Restore"/>.</summary>
    internal sealed record State(
        TransactionId Id, MerchantId MerchantId, PartyId PartyId, TransactionType Type, EntryDirection Direction, Money Amount,
        BusinessDate TransactionDate, string? Description, IReadOnlyList<TransactionLine> Lines, TransactionStatus Status,
        TransactionOrigin Origin, ExtractedEntryId? SourceExtractedEntryId, ConversionId? ConversionId, TransactionId? ReversalOfId,
        TransactionId? ReversedById, string? ReversalReason, IReadOnlyList<DocumentId> SupportingDocuments, DateTimeOffset RecordedAt,
        UserId RecordedBy, DateTimeOffset? PostedAt, UserId? PostedBy, IdempotencyKey IdempotencyKey);

    // Persistence only: rebuilds a stored aggregate without raising events. Visible to Platform.Infrastructure.
    internal static AccountTransaction Restore(State s)
    {
        var tx = new AccountTransaction
        {
            Id = s.Id, MerchantId = s.MerchantId, PartyId = s.PartyId, Type = s.Type, Direction = s.Direction, Amount = s.Amount,
            TransactionDate = s.TransactionDate, Description = s.Description, Status = s.Status, Origin = s.Origin,
            SourceExtractedEntryId = s.SourceExtractedEntryId, ConversionId = s.ConversionId, ReversalOfId = s.ReversalOfId,
            ReversedById = s.ReversedById, ReversalReason = s.ReversalReason, RecordedAt = s.RecordedAt, RecordedBy = s.RecordedBy,
            PostedAt = s.PostedAt, PostedBy = s.PostedBy, IdempotencyKey = s.IdempotencyKey,
        };
        tx._lines.AddRange(s.Lines);
        tx._supportingDocuments.AddRange(s.SupportingDocuments);
        return tx;
    }

    internal State ToState() => new(Id, MerchantId, PartyId, Type, Direction, Amount, TransactionDate, Description, Lines, Status, Origin,
        SourceExtractedEntryId, ConversionId, ReversalOfId, ReversedById, ReversalReason, SupportingDocuments, RecordedAt, RecordedBy,
        PostedAt, PostedBy, IdempotencyKey);

    /// <param name="registry">Currency decimals; defaults to <see cref="CurrencyRegistry.Default"/>.</param>
    public static AccountTransaction CreateDraft(MerchantId merchantId, NewTransaction request, UserId recordedBy, DateTimeOffset now,
        CurrencyRegistry? registry = null)
    {
        Guard.Actor(recordedBy);
        Guard.Against(request.Party.MerchantId != merchantId, "L01.PartyOfOtherMerchant",
            "The party belongs to another merchant.");
        Guard.Against(!Enum.IsDefined(request.Type), "TX.UnknownType", "Unknown transaction type.");
        Guard.Against(TransactionTypeRules.IsSystemOnly(request.Type), "TX.SystemOnlyType",
            $"{request.Type} is created by the system only.");

        var tx = new AccountTransaction
        {
            Id = TransactionId.New(),
            MerchantId = merchantId,
            PartyId = request.Party.Id,
            Type = request.Type,
            Status = TransactionStatus.Draft,
            Origin = request.SourceExtractedEntryId is null ? TransactionOrigin.Manual : TransactionOrigin.Extraction,
            SourceExtractedEntryId = request.SourceExtractedEntryId,
            RecordedAt = Guard.Utc(now),
            RecordedBy = recordedBy,
            IdempotencyKey = request.IdempotencyKey,
        };
        tx.ApplyEditableFields(request.Amount, request.Direction, request.Date, request.Description, request.Lines, registry);
        return tx;
    }

    /// <summary>
    /// Drafts are freely editable. Posted transactions are not (L03). Conversion legs are edited only through their conversion,
    /// and drafts created from an extracted entry carry the approved values, so they are locked too (correct the extraction instead).
    /// </summary>
    public void UpdateDraft(Money amount, EntryDirection? direction, BusinessDate date, string? description,
        IReadOnlyList<TransactionLine>? lines = null, CurrencyRegistry? registry = null)
    {
        EnsureDraft();
        EnsureNotSystemManaged();
        Guard.Against(Origin == TransactionOrigin.Extraction, "TX.ExtractionDraftLocked",
            "This draft carries approved extracted values; correct the extraction instead.");
        ApplyEditableFields(amount, direction, date, description, lines, registry);
    }

    public void AttachSupportingDocument(DocumentId documentId, MerchantId? documentMerchantId)
    {
        EnsureDraft();
        EnsureNotSystemManaged();
        Guard.Against(documentMerchantId != MerchantId, "L01.DocumentOfOtherMerchant",
            "The supporting document is not assigned to this transaction's merchant.");
        if (!_supportingDocuments.Contains(documentId)) _supportingDocuments.Add(documentId);
    }

    public void EnsureDeletable()
    {
        EnsureDraft();
        EnsureNotSystemManaged();
    }

    /// <summary>True when an incoming request with the same idempotency key describes this same transaction (L08).</summary>
    public bool MatchesRequest(NewTransaction request) =>
        request.Party.Id == PartyId
        && request.Type == Type
        && (request.Direction ?? TransactionTypeRules.FixedDirection(request.Type)) == Direction
        && request.Amount == Amount
        && request.Date == TransactionDate
        && request.SourceExtractedEntryId == SourceExtractedEntryId;

    /// <param name="partyHistory">Existing transactions of this party (any currency). Used for opening-balance rules (L09).</param>
    /// <param name="today">The merchant's business date today.</param>
    public void Post(UserId postedBy, DateTimeOffset now, BusinessDate today, IReadOnlyCollection<AccountTransaction> partyHistory)
    {
        Guard.Against(Type == TransactionType.ConversionLeg, "L05.PostThroughConversion",
            "Conversion legs are posted only through their conversion.");
        PostCore(postedBy, now, today, partyHistory);
    }

    /// <param name="linkedConversions">Conversions whose related payment is this transaction.</param>
    /// <returns>The posted Reversal transaction. This transaction becomes Reversed.</returns>
    public AccountTransaction Reverse(string reason, UserId by, DateTimeOffset now, BusinessDate today,
        IReadOnlyCollection<CurrencyConversion> linkedConversions)
    {
        Guard.Against(Type == TransactionType.ConversionLeg, "L05.ReverseThroughConversion",
            "A conversion leg is reversed only by reversing its conversion (both legs together).");
        Guard.Actor(by);
        // Only a posted conversion blocks; a draft one is simply discarded by the caller and can no longer post
        // because CurrencyConversion.Post re-checks that its payment is still posted.
        Guard.Against(linkedConversions.Any(c => c.RelatedPaymentId == Id && c.Status == TransactionStatus.Posted),
            "L05.ReverseConversionFirst", "Reverse the conversion linked to this payment first.");
        return ReverseCore(reason, by, now, today);
    }

    internal static AccountTransaction CreateConversionLeg(MerchantId merchantId, PartyId partyId, ConversionId conversionId,
        EntryDirection direction, Money amount, BusinessDate date, string description, IdempotencyKey key, UserId by, DateTimeOffset now)
    {
        Guard.Against(amount.Amount <= 0, "C02.NonPositiveAmount", "Transaction amount must be greater than zero.");
        return new AccountTransaction
        {
            Id = TransactionId.New(),
            MerchantId = merchantId,
            PartyId = partyId,
            Type = TransactionType.ConversionLeg,
            Direction = direction,
            Amount = amount,
            TransactionDate = date,
            Description = description,
            Status = TransactionStatus.Draft,
            Origin = TransactionOrigin.Conversion,
            ConversionId = conversionId,
            RecordedAt = Guard.Utc(now),
            RecordedBy = by,
            IdempotencyKey = key,
        };
    }

    internal void PostCore(UserId postedBy, DateTimeOffset now, BusinessDate today, IReadOnlyCollection<AccountTransaction> partyHistory)
    {
        Guard.Actor(postedBy);
        EnsureCanPost(today, partyHistory);
        Status = TransactionStatus.Posted;
        PostedAt = Guard.Utc(now);
        PostedBy = postedBy;
        Raise(new TransactionPosted(Id, MerchantId, PartyId, Type, Direction, Amount, TransactionDate, PostedAt.Value));
    }

    internal void EnsureCanPost(BusinessDate today, IReadOnlyCollection<AccountTransaction> partyHistory)
    {
        Guard.Against(Status != TransactionStatus.Draft, "L03.PostedIsImmutable", "Only a draft can be posted.");
        Guard.Against(Amount.Currency == CurrencyCode.SYP_UNSPECIFIED, "C04.UnspecifiedSyp",
            "Choose SYP or SYP_OLD before posting.");
        LedgerPostingPolicy.EnsureCanPost(this, partyHistory, today);
    }

    internal AccountTransaction ReverseCore(string reason, UserId by, DateTimeOffset now, BusinessDate today)
    {
        Guard.Against(Type == TransactionType.Reversal, "L04.ReversalCannotBeReversed", "A reversal cannot be reversed.");
        Guard.Against(Status == TransactionStatus.Reversed, "L04.AlreadyReversed", "This transaction was already reversed.");
        Guard.Against(Status != TransactionStatus.Posted, "L04.NotPosted", "Only a posted transaction can be reversed.");
        var why = Guard.NotBlank(reason, "REV.ReasonRequired", "A reversal reason is required.");
        var at = Guard.Utc(now);

        // Default to today so statements already sent are not changed retroactively; never earlier than the original.
        var date = today < TransactionDate ? TransactionDate : today;
        var reversal = new AccountTransaction
        {
            Id = TransactionId.New(),
            MerchantId = MerchantId,
            PartyId = PartyId,
            Type = TransactionType.Reversal,
            Direction = Direction.Opposite(),
            Amount = Amount,
            TransactionDate = date,
            Description = $"عكس: {why}",
            Status = TransactionStatus.Posted,
            Origin = TransactionOrigin.Reversal,
            ConversionId = ConversionId,
            ReversalOfId = Id,
            ReversalReason = why,
            RecordedAt = at,
            RecordedBy = by,
            PostedAt = at,
            PostedBy = by,
            IdempotencyKey = new IdempotencyKey($"rev:{Id}"),
        };
        Status = TransactionStatus.Reversed;
        ReversedById = reversal.Id;
        Raise(new TransactionReversed(Id, reversal.Id, MerchantId, PartyId, why, at));
        return reversal;
    }

    private void ApplyEditableFields(Money amount, EntryDirection? direction, BusinessDate date, string? description,
        IReadOnlyList<TransactionLine>? lines, CurrencyRegistry? registry)
    {
        Guard.Against(amount.Amount <= 0, "C02.NonPositiveAmount", "Transaction amount must be greater than zero.");
        var decimals = (registry ?? CurrencyRegistry.Default).Decimals(amount.Currency);
        Guard.Against(!Guard.FitsScale(amount.Amount, decimals), "MONEY.TooPreciseForCurrency",
            $"{amount.Currency} amounts have at most {decimals} decimals.");
        Guard.Against(direction is { } d && !Enum.IsDefined(d), "TX.UnknownDirection", "Unknown direction.");

        var fixedDirection = TransactionTypeRules.FixedDirection(Type);
        Guard.Against(fixedDirection is not null && direction is not null && direction != fixedDirection,
            "L02.DirectionMismatch", $"{Type} must be {fixedDirection}.");
        var resolved = fixedDirection ?? direction;
        Guard.Against(resolved is null, "L02.DirectionRequired", $"{Type} requires an explicit direction.");

        var text = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        Guard.Against(Type == TransactionType.Adjustment && text is null, "L02.AdjustmentNeedsDescription",
            "An adjustment requires a description.");

        Amount = amount;
        Direction = resolved!.Value;
        TransactionDate = date;
        Description = text;
        _lines.Clear();
        if (lines is not null) _lines.AddRange(lines);
    }

    private void EnsureDraft() =>
        Guard.Against(Status != TransactionStatus.Draft, "L03.PostedIsImmutable",
            "A posted transaction cannot be changed; reverse it and record a new one.");

    private void EnsureNotSystemManaged() =>
        Guard.Against(Type == TransactionType.ConversionLeg, "L05.LegManagedByConversion",
            "A conversion leg is changed only through its conversion.");

    /// <summary>True when this transaction carries exactly the approved values of an extracted entry.</summary>
    internal bool MatchesProposal(PartyId partyId, TransactionType type, EntryDirection direction, Money amount, BusinessDate date) =>
        PartyId == partyId && Type == type && Direction == direction && Amount == amount && TransactionDate == date;
}

/// <summary>Pure posting rules that need the party's existing transactions.</summary>
public static class LedgerPostingPolicy
{
    /// <summary>
    /// L07: an extracted entry becomes at most one non-draft transaction.
    /// L09: one opening balance per party and currency, nothing dated before it, and no future opening balance.
    /// </summary>
    public static void EnsureCanPost(AccountTransaction candidate, IReadOnlyCollection<AccountTransaction> partyHistory, BusinessDate today)
    {
        Guard.Against(candidate.SourceExtractedEntryId is { } source
                      && partyHistory.Any(t => t.Id != candidate.Id && t.AffectsBalance && t.SourceExtractedEntryId == source),
            "L07.DuplicateSource", "This extracted entry was already posted.");

        var relevant = partyHistory
            .Where(t => t.Id != candidate.Id
                        && t.MerchantId == candidate.MerchantId
                        && t.PartyId == candidate.PartyId
                        && t.Amount.Currency == candidate.Amount.Currency
                        && t.AffectsBalance)
            .ToList();

        var opening = relevant.FirstOrDefault(t => t.Type == TransactionType.OpeningBalance && t.Status == TransactionStatus.Posted);

        if (candidate.Type == TransactionType.OpeningBalance)
        {
            Guard.Against(opening is not null, "L09.DuplicateOpeningBalance",
                "This party already has an opening balance in this currency.");
            Guard.Against(candidate.TransactionDate > today, "L09.FutureOpeningBalance",
                "An opening balance cannot be dated in the future.");

            // A previously reversed opening balance and its reversal do not block a corrected one.
            var reversedOpenings = relevant
                .Where(t => t.Type == TransactionType.OpeningBalance && t.Status == TransactionStatus.Reversed)
                .Select(t => t.Id)
                .ToHashSet();
            var older = relevant.Any(t => t.TransactionDate < candidate.TransactionDate
                                          && !reversedOpenings.Contains(t.Id)
                                          && !(t.ReversalOfId is { } of && reversedOpenings.Contains(of)));
            Guard.Against(older, "L09.TransactionBeforeOpeningBalance",
                "Transactions dated before this opening balance already exist.");
            return;
        }

        Guard.Against(opening is not null && candidate.TransactionDate < opening.TransactionDate,
            "L09.TransactionBeforeOpeningBalance",
            $"No transaction may be dated before the opening balance ({opening?.TransactionDate}).");
    }
}

/// <summary>L08: the same idempotency key returns the first result and never posts twice.</summary>
public static class IdempotencyGuard
{
    /// <returns>The existing result to replay, or null when the request is new.</returns>
    public static T? Replay<T>(T? existing, Func<T, bool> sameRequest) where T : class
    {
        if (existing is null) return null;
        Guard.Against(!sameRequest(existing), "L08.KeyReusedWithDifferentRequest",
            "This idempotency key was already used for a different request.");
        return existing;
    }
}

public sealed record TransactionPosted(TransactionId TransactionId, MerchantId MerchantId, PartyId PartyId, TransactionType Type,
    EntryDirection Direction, Money Amount, BusinessDate TransactionDate, DateTimeOffset OccurredAt) : IDomainEvent;

public sealed record TransactionReversed(TransactionId TransactionId, TransactionId ReversalId, MerchantId MerchantId, PartyId PartyId,
    string Reason, DateTimeOffset OccurredAt) : IDomainEvent;
