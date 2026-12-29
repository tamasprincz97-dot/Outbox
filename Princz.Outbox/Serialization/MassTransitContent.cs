using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Princz.Outbox;

/// <summary>
/// What MassTransit 8.5 does with a message itself, without a reference to it: its JSON style and its correlation id. The tests
/// compare both with MassTransit.
/// </summary>
internal static class MassTransitContent
{
    /// <summary>A copy of <paramref name="options"/> that writes MassTransit's JSON: camelCase, <c>decimal</c> as text, every
    /// member of an object behind an interface, letters outside ASCII as they are. A setting of the caller stays.</summary>
    internal static JsonSerializerOptions Options(JsonSerializerOptions? options)
    {
        var native = options is null ? new JsonSerializerOptions() : new JsonSerializerOptions(options);
        native.PropertyNamingPolicy ??= JsonNamingPolicy.CamelCase;
        native.PropertyNameCaseInsensitive = true;
        native.Encoder ??= JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        // Last, so a converter of the caller for the same type wins.
        native.Converters.Add(new DecimalAsText());
        native.Converters.Add(new WholeObjectBehindInterface());
        return native;
    }

    // NumberHandling.WriteAsString would write every number as text.
    private sealed class DecimalAsText : JsonConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType != JsonTokenType.String ? reader.GetDecimal()
            : decimal.TryParse(reader.GetString(), NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var value) ? value
            : throw new JsonException();

        public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
    }

    // System.Text.Json writes only the members that the interface declares. A collection interface keeps its own handling, which
    // comes back here for its elements, and so does an interface that names a converter or its derived types.
    private sealed class WholeObjectBehindInterface : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsInterface
            && !typeof(IEnumerable).IsAssignableFrom(typeToConvert)
            && !(typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
            && !typeToConvert.IsDefined(typeof(JsonConverterAttribute), inherit: false)
            && !typeToConvert.IsDefined(typeof(JsonPolymorphicAttribute), inherit: false)
            && !typeToConvert.IsDefined(typeof(JsonDerivedTypeAttribute), inherit: false);

        public override JsonConverter? CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter?)Activator.CreateInstance(typeof(Converter<>).MakeGenericType(typeToConvert));

        private sealed class Converter<T> : JsonConverter<T> where T : class
        {
            // As without this converter.
            public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
                throw new NotSupportedException($"An object of the interface type {typeof(T)} cannot be made from JSON.");

            public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
                JsonSerializer.Serialize(writer, value, value.GetType(), options);
        }
    }

    // ponytail: reads the property by reflection, one boxed Guid per message; compile a delegate if a profile shows it.
    private static readonly ConcurrentDictionary<Type, PropertyInfo?> s_correlation = new();
    private static readonly string[] s_names = ["CorrelationId", "EventId", "CommandId"];

    /// <summary>
    /// MassTransit's correlation id of <paramref name="message"/>: <c>CorrelatedBy&lt;Guid&gt;</c>, else the first property of type
    /// <see cref="Guid"/> or <c>Guid?</c> named CorrelationId, EventId or CommandId. The property is chosen once per type: when it
    /// holds no id, the next name is not tried.
    /// </summary>
    internal static Guid? CorrelationOf(object message) =>
        s_correlation.GetOrAdd(message.GetType(), CorrelationProperty)?.GetValue(message) is Guid id && id != Guid.Empty ? id : null;

    private static PropertyInfo? CorrelationProperty(Type type)
    {
        foreach (var contract in type.GetInterfaces())
            if (contract.IsGenericType && contract.GetGenericTypeDefinition().FullName == "MassTransit.CorrelatedBy`1"
                && contract.GetGenericArguments()[0] == typeof(Guid))
                return contract.GetProperty("CorrelationId");
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        foreach (var name in s_names)
            foreach (var property in properties)
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && property.GetMethod is { IsPublic: true }
                    && property.GetIndexParameters().Length == 0
                    && (property.PropertyType == typeof(Guid) || property.PropertyType == typeof(Guid?)))
                    return property;
        return null;
    }
}
