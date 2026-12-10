namespace Platform.Domain.SharedKernel;

/// <summary>Strongly typed identifiers. UUID v7 for time ordering; Guid.Empty is rejected.</summary>
internal static class StronglyTypedId
{
    public static Guid Validate(Guid value, string type)
    {
        Guard.Against(value == Guid.Empty, "ID.Empty", $"{type} cannot be empty.");
        return value;
    }
}

public readonly record struct MerchantId(Guid Value)
{
    public Guid Value { get; } = StronglyTypedId.Validate(Value, nameof(MerchantId));
    public static MerchantId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString();
}

public readonly record struct PartyId(Guid Value)
{
    public Guid Value { get; } = StronglyTypedId.Validate(Value, nameof(PartyId));
    public static PartyId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString();
}

public readonly record struct UserId(Guid Value)
{
    public Guid Value { get; } = StronglyTypedId.Validate(Value, nameof(UserId));
    public static UserId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString();
}

public readonly record struct RateQuoteId(Guid Value)
{
    public Guid Value { get; } = StronglyTypedId.Validate(Value, nameof(RateQuoteId));
    public static RateQuoteId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString();
}

public readonly record struct TransactionId(Guid Value) : IComparable<TransactionId>
{
    public Guid Value { get; } = StronglyTypedId.Validate(Value, nameof(TransactionId));
    public static TransactionId New() => new(Guid.CreateVersion7());
    public int CompareTo(TransactionId other) => Value.CompareTo(other.Value);
    public override string ToString() => Value.ToString();
}

public readonly record struct ConversionId(Guid Value)
{
    public Guid Value { get; } = StronglyTypedId.Validate(Value, nameof(ConversionId));
    public static ConversionId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString();
}

public readonly record struct DocumentId(Guid Value)
{
    public Guid Value { get; } = StronglyTypedId.Validate(Value, nameof(DocumentId));
    public static DocumentId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString();
}

public readonly record struct DocumentPageId(Guid Value)
{
    public Guid Value { get; } = StronglyTypedId.Validate(Value, nameof(DocumentPageId));
    public static DocumentPageId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString();
}

public readonly record struct ProcessingRunId(Guid Value)
{
    public Guid Value { get; } = StronglyTypedId.Validate(Value, nameof(ProcessingRunId));
    public static ProcessingRunId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString();
}

public readonly record struct ExtractionRecordId(Guid Value)
{
    public Guid Value { get; } = StronglyTypedId.Validate(Value, nameof(ExtractionRecordId));
    public static ExtractionRecordId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString();
}

public readonly record struct ExtractedEntryId(Guid Value)
{
    public Guid Value { get; } = StronglyTypedId.Validate(Value, nameof(ExtractedEntryId));
    public static ExtractedEntryId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString();
}

public readonly record struct ObservationId(Guid Value)
{
    public Guid Value { get; } = StronglyTypedId.Validate(Value, nameof(ObservationId));
    public static ObservationId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString();
}

public readonly record struct StatementId(Guid Value)
{
    public Guid Value { get; } = StronglyTypedId.Validate(Value, nameof(StatementId));
    public static StatementId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString();
}
