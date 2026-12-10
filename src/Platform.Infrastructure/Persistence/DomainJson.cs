using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Platform.Domain.Currency;
using Platform.Domain.SharedKernel;

namespace Platform.Infrastructure.Persistence;

/// <summary>JSON for jsonb columns (snapshots, lines, stages) and event payloads: camelCase, enums as names, ids as plain uuids.</summary>
public static class DomainJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            WriteIndented = false,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new BusinessDateConverter());
        options.Converters.Add(new StronglyTypedIdConverterFactory());
        // System.Text.Json builds structs with their default constructor, which would skip validation and lose get-only values.
        options.Converters.Add(new CurrencyPairConverter());
        options.Converters.Add(new MoneyConverter());
        options.Converters.Add(new BoundingBoxConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static string SerializeEvent(object value) => JsonSerializer.Serialize(value, value.GetType(), Options);

    public static T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException($"Could not read {typeof(T).Name}.");

    private sealed class BusinessDateConverter : JsonConverter<BusinessDate>
    {
        public override BusinessDate Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            new(DateOnly.ParseExact(reader.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture));

        public override void Write(Utf8JsonWriter writer, BusinessDate value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static Dictionary<string, JsonElement> ReadObject(ref Utf8JsonReader reader)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.OrdinalIgnoreCase);
    }

    private sealed class CurrencyPairConverter : JsonConverter<CurrencyPair>
    {
        public override CurrencyPair Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var o = ReadObject(ref reader);
            return new CurrencyPair(Enum.Parse<CurrencyCode>(o["base"].GetString()!), Enum.Parse<CurrencyCode>(o["quote"].GetString()!));
        }

        public override void Write(Utf8JsonWriter writer, CurrencyPair value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("base", value.Base.ToString());
            writer.WriteString("quote", value.Quote.ToString());
            writer.WriteEndObject();
        }
    }

    private sealed class MoneyConverter : JsonConverter<Money>
    {
        public override Money Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var o = ReadObject(ref reader);
            return new Money(o["amount"].GetDecimal(), Enum.Parse<CurrencyCode>(o["currency"].GetString()!));
        }

        public override void Write(Utf8JsonWriter writer, Money value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteNumber("amount", value.Amount);
            writer.WriteString("currency", value.Currency.ToString());
            writer.WriteEndObject();
        }
    }

    /// <summary>Stored as {x,y,w,h} in 0..1 (see extracted_fields.bbox).</summary>
    private sealed class BoundingBoxConverter : JsonConverter<BoundingBox>
    {
        public override BoundingBox Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var o = ReadObject(ref reader);
            return new BoundingBox(o["x"].GetDecimal(), o["y"].GetDecimal(), o["w"].GetDecimal(), o["h"].GetDecimal());
        }

        public override void Write(Utf8JsonWriter writer, BoundingBox value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteNumber("x", value.X);
            writer.WriteNumber("y", value.Y);
            writer.WriteNumber("w", value.Width);
            writer.WriteNumber("h", value.Height);
            writer.WriteEndObject();
        }
    }

    /// <summary>Any domain id: a record struct in SharedKernel with a Guid Value property and a Guid constructor.</summary>
    private sealed class StronglyTypedIdConverterFactory : JsonConverterFactory
    {
        private static readonly ConcurrentDictionary<Type, bool> Cache = new();

        public override bool CanConvert(Type typeToConvert) => Cache.GetOrAdd(typeToConvert, static t =>
            t is { IsValueType: true, Namespace: "Platform.Domain.SharedKernel" } && t.Name.EndsWith("Id", StringComparison.Ordinal)
            && t.GetProperty("Value")?.PropertyType == typeof(Guid) && t.GetConstructor([typeof(Guid)]) is not null);

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(IdConverter<>).MakeGenericType(typeToConvert))!;

        private sealed class IdConverter<T> : JsonConverter<T> where T : struct
        {
            private static readonly ConstructorInfo Ctor = typeof(T).GetConstructor([typeof(Guid)])!;
            private static readonly PropertyInfo Value = typeof(T).GetProperty("Value")!;

            public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
                (T)Ctor.Invoke([reader.GetGuid()]);

            public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
                writer.WriteStringValue((Guid)Value.GetValue(value)!);
        }
    }
}
