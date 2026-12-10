using Xin.Agent.Core;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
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
            catalog.RegisterActivity(new(descriptor.TypeName, ["text"], exits, [], ["result"],
                Configuration: configuration.ToArray(), Version: descriptor.Version, GrantType: registration.GrantType, GrantId: registration.GrantId, NativeType: descriptor.TypeName));
        }
    }
}

public abstract class ModuleActivity : WorkflowBlock
{
    public abstract ValueTask<(string Output, string Outcome)> InvokeAsync(ActivityExecutionContext context, string input);
}
