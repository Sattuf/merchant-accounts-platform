using System.Globalization;
using System.Text.RegularExpressions;

namespace Platform.Domain.SharedKernel;

/// <summary>The date written on the paper. Separate from RecordedAt / ApprovedAt (UTC instants).</summary>
public readonly record struct BusinessDate(DateOnly Value) : IComparable<BusinessDate>
{
    public static BusinessDate Of(int year, int month, int day) => new(new DateOnly(year, month, day));

    public int CompareTo(BusinessDate other) => Value.CompareTo(other.Value);

    public static bool operator <(BusinessDate a, BusinessDate b) => a.Value < b.Value;
    public static bool operator >(BusinessDate a, BusinessDate b) => a.Value > b.Value;
    public static bool operator <=(BusinessDate a, BusinessDate b) => a.Value <= b.Value;
    public static bool operator >=(BusinessDate a, BusinessDate b) => a.Value >= b.Value;

    public override string ToString() => Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
}

public readonly record struct IdempotencyKey
{
    public const int MaxLength = 128;

    public string Value { get; }

    public IdempotencyKey(string value)
    {
        var trimmed = Guard.NotBlank(value, "IDEM.Empty", "Idempotency key is required.");
        Guard.Against(trimmed.Length > MaxLength, "IDEM.TooLong", $"Idempotency key exceeds {MaxLength} characters.");
        Value = trimmed;
    }

    public override string ToString() => Value;
}

public readonly partial record struct Sha256Hash
{
    public string Value { get; }

    public Sha256Hash(string value)
    {
        Guard.Against(value is null || !HexPattern().IsMatch(value), "HASH.Invalid",
            "SHA-256 must be 64 lowercase hex characters.");
        Value = value!;
    }

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex HexPattern();

    public override string ToString() => Value;
}

public readonly record struct PageReference
{
    public DocumentId DocumentId { get; }
    public int PageNumber { get; }
    public int? LineNumber { get; }

    public PageReference(DocumentId documentId, int pageNumber, int? lineNumber = null)
    {
        Guard.Against(pageNumber < 1, "PAGE.Invalid", "Page numbers start at 1.");
        Guard.Against(lineNumber is < 1, "PAGE.InvalidLine", "Line numbers start at 1.");
        DocumentId = documentId;
        PageNumber = pageNumber;
        LineNumber = lineNumber;
    }
}

/// <summary>Ratios 0..1 relative to the original page image after the recorded rotation.</summary>
public readonly record struct BoundingBox
{
    public decimal X { get; }
    public decimal Y { get; }
    public decimal Width { get; }
    public decimal Height { get; }

    public BoundingBox(decimal x, decimal y, decimal width, decimal height)
    {
        Guard.Against(x is < 0 or > 1 || y is < 0 or > 1, "BBOX.Invalid", "Box origin must be within 0..1.");
        Guard.Against(width <= 0 || height <= 0, "BBOX.Invalid", "Box size must be positive.");
        Guard.Against(x + width > 1 || y + height > 1, "BBOX.Invalid", "Box must stay inside the page.");
        (X, Y, Width, Height) = (x, y, width, height);
    }
}

public enum ConfidenceSource
{
    Model = 1,
    Ocr = 2,
    Rule = 3,
}

/// <summary>A review hint only. It never grants approval (X04).</summary>
public readonly record struct Confidence
{
    public decimal Value { get; }
    public ConfidenceSource Source { get; }

    public Confidence(decimal value, ConfidenceSource source)
    {
        Guard.Against(value is < 0 or > 1, "CONF.Invalid", "Confidence must be within 0..1.");
        Value = value;
        Source = source;
    }
}
