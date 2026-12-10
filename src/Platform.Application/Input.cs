using System.Globalization;
using Platform.Domain.SharedKernel;

namespace Platform.Application;

/// <summary>Parses request values into domain types. Invalid input is reported with a stable code (INPUT.*).</summary>
public static class Input
{
    public static T Enum<T>(string? value, string field) where T : struct, System.Enum
    {
        Guard.Against(string.IsNullOrWhiteSpace(value) || int.TryParse(value, out _) || !System.Enum.TryParse<T>(value, false, out var parsed)
                      || !System.Enum.IsDefined(parsed),
            "INPUT.Invalid", $"'{field}' has an invalid value.");
        System.Enum.TryParse<T>(value, false, out var result);
        return result;
    }

    public static T? OptionalEnum<T>(string? value, string field) where T : struct, System.Enum =>
        string.IsNullOrWhiteSpace(value) ? null : Enum<T>(value, field);

    public static decimal Decimal(string? value, string field)
    {
        Guard.Against(!decimal.TryParse(value?.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var result),
            "INPUT.Invalid", $"'{field}' must be a number like 1234.50.");
        return result;
    }

    public static decimal? OptionalDecimal(string? value, string field) =>
        string.IsNullOrWhiteSpace(value) ? null : Decimal(value, field);

    public static BusinessDate Date(string? value, string field)
    {
        Guard.Against(!DateOnly.TryParseExact(value?.Trim(), Formats.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date),
            "INPUT.Invalid", $"'{field}' must be a date (yyyy-MM-dd).");
        return new BusinessDate(date);
    }

    public static BusinessDate? OptionalDate(string? value, string field) =>
        string.IsNullOrWhiteSpace(value) ? null : Date(value, field);

    public static Money Money(string? amount, string? currency, string field = "amount") =>
        new(Decimal(amount, field), Enum<CurrencyCode>(currency, "currency"));

    /// <summary>The client's Idempotency-Key, or a fresh one when the client sent none (no replay protection then).</summary>
    public static IdempotencyKey Key(string? header) =>
        new(string.IsNullOrWhiteSpace(header) ? $"auto:{Guid.CreateVersion7()}" : header);

    public static string Text(string? value, string field)
    {
        Guard.Against(string.IsNullOrWhiteSpace(value), "INPUT.Required", $"'{field}' is required.");
        return value!.Trim();
    }
}
