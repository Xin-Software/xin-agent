using Xin.Agent.Core;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Schema;
using System.Text.Json.Nodes;
using Elsa.Extensions;
using Elsa.Features.Services;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Xin.Agent.Workflows;

[AttributeUsage(AttributeTargets.Property)]
public sealed class RegisteredToolReferenceAttribute : Attribute;

public sealed record AuthorableActivity(Type Type, string? GrantType, string? GrantId, BlockDescriptor? Projection = null);

public static class AuthoringExtensions
{
    public static void AddAuthorableActivity<T>(this IModule module, string? grantType = null, string? grantId = null)
        where T : ModuleActivity
    {
        if ((grantType == null) != (grantId == null)) throw new ArgumentException("Incomplete activity grant");
        module.AddActivity<T>();
        module.Services.AddSingleton(new AuthorableActivity(typeof(T), grantType, grantId));
    }

    public static void AddWorkflowActivity<T>(this IModule module, BlockDescriptor projection)
        where T : WorkflowBlock
    {
        module.AddActivity<T>();
        module.Services.AddSingleton(new AuthorableActivity(typeof(T), null, null, projection));
    }

    internal static async Task LoadDescriptors(IServiceProvider services, Catalog catalog)
    {
        var lookup = services.GetRequiredService<IActivityRegistryLookupService>();
        foreach (var registration in services.GetServices<AuthorableActivity>())
        {
            var descriptor = await lookup.FindAsync(d => d.ClrType == registration.Type)
                ?? throw new InvalidDataException($"Missing Elsa descriptor for {registration.Type}");
            if (registration.Projection is { } projection)
            {
                catalog.RegisterActivity(projection with { NativeType = descriptor.TypeName, Version = descriptor.Version });
                continue;
            }
            var configuration = new List<ActivityField>();
            foreach (var input in descriptor.Inputs.Where(i => i.Name != nameof(WorkflowBlock.Settings)))
            {
                var property = registration.Type.GetProperty(input.Name)!;
                var range = property.GetCustomAttribute<RangeAttribute>();
                var length = property.GetCustomAttribute<StringLengthAttribute>();
                var fieldName = JsonNamingPolicy.CamelCase.ConvertName(input.Name);
                if (fieldName is "id" or "type" or "version" or "settings" || input.IsSensitive)
                    throw new InvalidDataException($"Input cannot be authored: {input.Name}");
                var initial = JsonSerializer.SerializeToElement(input.DefaultValue);
                var field = input.Type.Name switch
                {
                    "Int32" when range?.Minimum is int min && range.Maximum is int max => new ActivityField(fieldName, "Int32", initial, min, max),
                    "Boolean" => new ActivityField(fieldName, "Boolean", initial),
                    "String" when length != null && length.MaximumLength <= 8192 => new ActivityField(fieldName, "String", initial, length.MinimumLength, length.MaximumLength),
                    _ => throw new InvalidDataException($"Unsupported configuration schema for {descriptor.TypeName}.{input.Name}")
                };
                if (!field.Accepts(initial)) throw new InvalidDataException($"Invalid default for {input.Name}");
                if (property.IsDefined(typeof(RegisteredToolReferenceAttribute))) field = field with { ResourceType = "tool" };
                configuration.Add(field);
            }
            var exits = descriptor.Ports.Select(p => p.Name).ToArray();
            if (exits.Length == 0 || exits.Any(e => !WorkflowDesign.Identifier(e)))
                throw new InvalidDataException($"Invalid authorable outcomes for {descriptor.TypeName}");
            var module = registration.Type.BaseType;
            while (module != null && !(module.IsGenericType && module.GetGenericTypeDefinition() == typeof(ModuleActivity<,>)))
                module = module.BaseType;
            var runtimeInput = module == null ? (JsonElement?)null : NativeSchema(module.GetGenericArguments()[0]);
            var runtimeOutput = module == null ? (JsonElement?)null : NativeSchema(descriptor.Outputs.Single(o => o.Name == "Result").Type);
            catalog.RegisterActivity(new(descriptor.TypeName, ["text"], exits, [], ["result"],
                Configuration: configuration.ToArray(), Version: descriptor.Version, GrantType: registration.GrantType, GrantId: registration.GrantId, NativeType: descriptor.TypeName,
                InputSchema: runtimeInput, OutputSchema: runtimeOutput));
        }
    }

    private static JsonElement NativeSchema(Type type)
    {
        var options = new JsonSerializerOptions(WorkflowDesign.Json) { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict };
        options.MakeReadOnly(populateMissingResolver: true);
        try
        {
            var node = options.GetJsonSchemaAsNode(type, new JsonSchemaExporterOptions
            {
                TreatNullObliviousAsNonNullable = true,
                TransformSchemaNode = (context, schema) =>
                {
                    if (schema is not JsonObject obj) return schema;
                    var native = Nullable.GetUnderlyingType(context.TypeInfo.Type) ?? context.TypeInfo.Type;
                    if (native == typeof(float) || native == typeof(Half))
                        throw new InvalidDataException("Use a portable number representation such as double or decimal.");
                    if (native.IsEnum)
                    {
                        var values = Enum.GetValues(native).Cast<object>().Select(value => JsonSerializer.SerializeToNode(value, native, options)).ToArray();
                        obj["enum"] = new JsonArray(values);
                        if (obj["type"] is JsonArray kinds && kinds.Any(k => k?.GetValue<string>() == "null"))
                            obj["enum"]!.AsArray().Add((JsonNode?)null);
                    }
                    (long Min, long Max)? bounds = Type.GetTypeCode(native) switch
                    {
                        TypeCode.Byte => (byte.MinValue, byte.MaxValue),
                        TypeCode.SByte => (sbyte.MinValue, sbyte.MaxValue),
                        TypeCode.Int16 => (short.MinValue, short.MaxValue),
                        TypeCode.UInt16 => (ushort.MinValue, ushort.MaxValue),
                        TypeCode.Int32 => (int.MinValue, int.MaxValue),
                        TypeCode.UInt32 => (uint.MinValue, uint.MaxValue),
                        TypeCode.UInt64 => (0, ValueSchema.MaximumInteger),
                        _ => null
                    };
                    if (bounds is { } range) { obj["minimum"] = range.Min; obj["maximum"] = range.Max; }
                    foreach (var attribute in context.PropertyInfo?.AttributeProvider?.GetCustomAttributes(typeof(ValidationAttribute), true) ?? [])
                    {
                        switch (attribute)
                        {
                            case RangeAttribute { Minimum: int min, Maximum: int max } constraint when !constraint.MinimumIsExclusive && !constraint.MaximumIsExclusive && bounds.HasValue:
                                obj["minimum"] = Math.Max(bounds.Value.Min, min);
                                obj["maximum"] = Math.Min(bounds.Value.Max, max);
                                break;
                            default: throw new InvalidDataException($"Unsupported native constraint on {context.PropertyInfo!.Name}: {attribute.GetType().Name}");
                        }
                    }
                    return obj;
                }
            });
            return ValueSchema.Compile(JsonSerializer.SerializeToElement(node)).Document;
        }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException)
        {
            throw new InvalidDataException($"Unsupported native workflow contract {type.Name}: {error.Message}", error);
        }
    }
}

public abstract class ModuleActivity : WorkflowBlock
{
    public abstract ValueTask<(string Output, string Outcome)> InvokeAsync(ActivityExecutionContext context, string input);
}

internal interface ITypedModuleActivity
{
    ValueTask<(JsonElement Value, string Outcome)> InvokeValue(ActivityExecutionContext context, JsonElement value);
}

public abstract class ModuleActivity<TInput, TResult> : ModuleActivity, ITypedModuleActivity
{
    [Elsa.Workflows.Attributes.Output]
    public Output<TResult> Result { get; set; } = new();

    protected abstract ValueTask<(TResult Result, string Outcome)> Evaluate(ActivityExecutionContext context, TInput input);

    private static TInput ReadInput(JsonElement value)
    {
        try { return value.Deserialize<TInput>(WorkflowDesign.Json)!; }
        catch (JsonException) when (value.GetRawText().IndexOfAny(['.', 'e', 'E']) >= 0)
        {
            // CLR integral readers require an integer token spelling. JSON Schema also accepts 1.0 and 1e0.
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream)) WriteNativeValue(writer, value);
            return JsonSerializer.Deserialize<TInput>(stream.ToArray(), WorkflowDesign.Json)!;
        }
    }

    private static void WriteNativeValue(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when ValueSchema.Numeric(value, out var n) && decimal.Truncate(n) == n:
                writer.WriteNumberValue((long)n);
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteNativeValue(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteNativeValue(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            default: value.WriteTo(writer); break;
        }
    }

    async ValueTask<(JsonElement Value, string Outcome)> ITypedModuleActivity.InvokeValue(ActivityExecutionContext context, JsonElement value)
    {
        var input = ReadInput(value);
        var (result, outcome) = await Evaluate(context, input);
        context.Set(Result, result);
        return (JsonSerializer.SerializeToElement(result, WorkflowDesign.Json), outcome);
    }

    public sealed override async ValueTask<(string Output, string Outcome)> InvokeAsync(ActivityExecutionContext context, string input)
    {
        var (value, outcome) = await ((ITypedModuleActivity)this).InvokeValue(context, JsonSerializer.Deserialize<JsonElement>(input));
        return (value.GetRawText(), outcome);
    }
}
