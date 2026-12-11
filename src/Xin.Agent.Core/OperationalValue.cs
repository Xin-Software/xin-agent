using System.Text.Json;
using System.Text.Json.Serialization;

namespace Xin.Agent.Core;

// Runtime-only cases. Schema export continues to describe the module's TInput/TResult.
internal sealed record Successful<T>(T Value);
internal sealed record FailureEvidence(string RunId, string VisitId);
internal sealed record OperationalFailure(string Code, string Message, FailureEvidence? Evidence = null);
internal sealed record OperationalCancelled(string SourceId, FailureEvidence Evidence);

[JsonConverter(typeof(OperationalValueConverter))]
internal union OperationalValue<T>(Successful<T>, OperationalFailure, OperationalCancelled);

// Native union JSON is not a durable discriminator: an application object can have the
// same shape as an operational case. Never infer the case from ordinary JSON properties.
internal sealed class OperationalValueConverter : JsonConverterFactory
{
    public override bool CanConvert(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(OperationalValue<>);

    public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(typeof(Converter<>).MakeGenericType(type.GetGenericArguments()))!;

    private sealed class Converter<T> : JsonConverter<OperationalValue<T>>
    {
        public override OperationalValue<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid operational value envelope.");
            var fields = root.EnumerateObject().ToArray();
            if (fields.Length != 3 || fields.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != 3 ||
                !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1 ||
                !root.TryGetProperty("case", out var kind) || kind.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("payload", out var payload))
                throw new JsonException("Invalid operational value envelope.");
            return kind.GetString() switch
            {
                "success" => new Successful<T>(payload.Deserialize<T>(options)!),
                "failure" => ReadFailure(payload, options),
                "cancelled" => ReadCancelled(payload, options),
                _ => throw new JsonException("Unknown operational value case.")
            };
        }

        private static OperationalFailure ReadFailure(JsonElement payload, JsonSerializerOptions options)
        {
            var value = payload.Deserialize<OperationalFailure>(options);
            if (value == null || string.IsNullOrWhiteSpace(value.Code) || string.IsNullOrWhiteSpace(value.Message) ||
                value.Code.Length > 128 || value.Message.Length > 2048 || value.Evidence != null && !ValidEvidence(value.Evidence))
                throw new JsonException("Invalid operational failure.");
            return value;
        }

        private static OperationalCancelled ReadCancelled(JsonElement payload, JsonSerializerOptions options)
        {
            var value = payload.Deserialize<OperationalCancelled>(options);
            if (value == null || !WorkflowDesign.Identifier(value.SourceId) || !ValidEvidence(value.Evidence))
                throw new JsonException("Invalid operational cancellation.");
            return value;
        }

        private static bool ValidEvidence(FailureEvidence? evidence) => evidence != null &&
            !string.IsNullOrWhiteSpace(evidence.RunId) && evidence.RunId.Length <= 128 &&
            !string.IsNullOrWhiteSpace(evidence.VisitId) && evidence.VisitId.Length <= 128;

        public override void Write(Utf8JsonWriter writer, OperationalValue<T> value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            switch (value)
            {
                case Successful<T> success:
                    writer.WriteString("case", "success");
                    writer.WritePropertyName("payload");
                    JsonSerializer.Serialize(writer, success.Value, options);
                    break;
                case OperationalFailure failure:
                    writer.WriteString("case", "failure");
                    writer.WritePropertyName("payload");
                    JsonSerializer.Serialize(writer, failure, options);
                    break;
                case OperationalCancelled cancelled:
                    writer.WriteString("case", "cancelled");
                    writer.WritePropertyName("payload");
                    JsonSerializer.Serialize(writer, cancelled, options);
                    break;
                default: throw new JsonException("An uninitialised union is not a produced value.");
            }
            writer.WriteEndObject();
        }
    }
}

internal static class FunctionalBinding
{
    internal static OperationalValue<TResult> Map<TInput, TResult>(OperationalValue<TInput> input,
        Func<TInput, OperationalValue<TResult>> execute) => input switch
        {
            Successful<TInput> success => execute(success.Value),
            OperationalFailure failure => failure,
            OperationalCancelled cancelled => cancelled,
            _ => throw new InvalidOperationException("A missing input cannot be functionally bound.")
        };

    // No catch-all exception handling: infrastructure faults and uncertainty remain faults.
    internal static async ValueTask<OperationalValue<TResult>> Bind<TInput, TResult>(OperationalValue<TInput> input,
        Func<TInput, ValueTask<OperationalValue<TResult>>> execute,
        Func<OperationalFailure, ValueTask<OperationalValue<TResult>>>? recover = null) => input switch
        {
            Successful<TInput> success => await execute(success.Value),
            OperationalFailure failure => recover == null ? failure : await recover(failure),
            OperationalCancelled cancelled => cancelled,
            _ => throw new InvalidOperationException("A missing input cannot be functionally bound.")
        };
}

internal sealed record OperationalInput(string Id, bool Required, OperationalValue<JsonElement>? Value);
internal sealed record UnsuccessfulInput(string Id, OperationalValue<JsonElement> Value);
internal sealed record BoundInputs(OperationalValue<IReadOnlyDictionary<string, JsonElement>> Value, UnsuccessfulInput[] Contributions);

internal static class FunctionalInputs
{
    // Stable identities, not arrival order, select among equivalent operational cases.
    // The complete unsuccessful set is retained for evidence by the execution adapter.
    internal static BoundInputs Resolve(IEnumerable<OperationalInput> inputs)
    {
        var ordered = inputs.OrderBy(input => input.Id, StringComparer.Ordinal).ToArray();
        if (ordered.Length > 256 || ordered.Select(input => input.Id).Distinct(StringComparer.Ordinal).Count() != ordered.Length ||
            ordered.Any(input => string.IsNullOrWhiteSpace(input.Id)))
            throw new InvalidDataException("Invalid input identities.");
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var unsuccessful = new List<UnsuccessfulInput>();
        foreach (var input in ordered)
        {
            if (input.Value == null)
            {
                if (input.Required) throw new InvalidDataException("A required input is missing.");
                continue;
            }
            switch (input.Value.Value)
            {
                case Successful<JsonElement> success when success.Value.ValueKind != JsonValueKind.Undefined:
                    values.Add(input.Id, success.Value);
                    break;
                case OperationalFailure or OperationalCancelled:
                    unsuccessful.Add(new(input.Id, input.Value.Value));
                    break;
                default: throw new InvalidDataException("An uninitialised input is not a produced value.");
            }
        }
        foreach (var input in unsuccessful)
            if (input.Value is OperationalCancelled cancelled) return new(cancelled, unsuccessful.ToArray());
        foreach (var input in unsuccessful)
            if (input.Value is OperationalFailure failure) return new(failure, unsuccessful.ToArray());
        return new(new Successful<IReadOnlyDictionary<string, JsonElement>>(values), []);
    }
}
