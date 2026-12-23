using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Mulse.Modules.Sdk;

/// <summary>Optional declared JSON shapes. Discovery must not execute mapping functions or read data-property values.</summary>
public interface IModuleDataContractProvider
{
    ModuleDataContract DescribeDataContract();
}

/// <summary>Serializable metadata only; never carries CLR types, converters or delegates across a package lease.</summary>
public sealed record ModuleDataShape(
    string Kind,
    bool? Nullable,
    IReadOnlyList<ModuleDataProperty> Properties,
    ModuleDataShape? Item = null,
    string? Reason = null);

public sealed record ModuleDataProperty(string Name, bool Required, ModuleDataShape Shape);
public sealed record ModuleDataContract(int Version, ModuleDataShape? Input, ModuleDataShape? Output);

public static class ModuleDataContracts
{
    public const string FingerprintSetting = "__dataContract";
    public const int MaxDepth = 8;
    public const int MaxProperties = 256;

    public static string Fingerprint(ModuleDataContract contract)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(contract)))).ToLowerInvariant();

    /// <summary>An opt-in binding rejects changed contracts; unbound existing module settings keep their behavior.</summary>
    public static void ValidateBinding(IModuleDataContractProvider module, ModuleStepDefinition step)
    {
        if (!step.Settings.TryGetValue(FingerprintSetting, out var expected)) return;
        if (expected is not { Length: 64 } || !string.Equals(expected, Fingerprint(module.DescribeDataContract()), StringComparison.Ordinal))
            throw new InvalidOperationException($"Module '{step.Module}' data contract changed or its reviewed fingerprint is invalid. Refresh and review the installed contract before running this mapping.");
    }

    public static ModuleDataContract Describe(Type? input, Type? output, JsonSerializerOptions options)
    {
        var metadataOptions = new JsonSerializerOptions(options)
        {
            TypeInfoResolver = options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()
        };
        metadataOptions.MakeReadOnly();
        return new(1, input is null ? null : DescribeRoot(input, metadataOptions, false),
            output is null ? null : DescribeRoot(output, metadataOptions, true));
    }

    private static ModuleDataShape DescribeRoot(Type type, JsonSerializerOptions options, bool output)
    {
        var count = 0;
        return DescribeShape(type, options, output, null, 0, new HashSet<Type>(), ref count);
    }

    private static ModuleDataShape DescribeShape(Type type, JsonSerializerOptions options, bool output, bool? nullable,
        int depth, HashSet<Type> ancestors, ref int count, JsonNumberHandling? numberHandling = null)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        if (underlying is not null) { type = underlying; nullable = true; }
        else if (type.IsValueType) nullable = false;
        if (depth > MaxDepth || ++count > MaxProperties) return Unknown(nullable, "Contract depth or property limit exceeded.");
        if (!ancestors.Add(type)) return Unknown(nullable, "Recursive types require an explicit finite mapping shape.");
        try
        {
            if (type.IsCollectible && options.TypeInfoResolver is not JsonSerializerContext)
                return Unknown(nullable, "Collectible type inspection requires a directly supplied package-local source-generated JSON context. Reflection or wrapped resolvers can retain the unloaded plugin.");
            JsonTypeInfo info;
            try { info = options.GetTypeInfo(type); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
            { return Unknown(nullable, "JSON metadata unavailable: " + ex.Message); }
            var effectiveNumberHandling = numberHandling ?? info.NumberHandling ?? options.NumberHandling;
            if (info.PolymorphismOptions is not null) return Unknown(nullable, "Polymorphic serialization requires an explicit mapping shape.");
            if (info.Converter.GetType().Assembly != typeof(JsonSerializer).Assembly)
                return Unknown(nullable, "Custom converters require an explicit mapping shape.");
            if (info.Kind == JsonTypeInfoKind.Object)
            {
                var properties = new List<ModuleDataProperty>();
                foreach (var property in info.Properties)
                {
                    if (output ? property.Get is null : property.Get is null && property.Set is null && !property.IsRequired) continue;
                    if (property.Name.Length > 4096 || properties.Count >= MaxProperties || count >= MaxProperties)
                        return Unknown(nullable, "Contract property/name limit exceeded.");
                    if (property.IsExtensionData) return Unknown(nullable, "Extension-data properties require an explicit mapping shape.");
                    bool? propertyNullable = null;
#if NET9_0_OR_GREATER
                    propertyNullable = output ? property.IsGetNullable : property.IsSetNullable;
#endif
                    var shape = property.CustomConverter is null
                        ? DescribeShape(property.PropertyType, options, output, propertyNullable, depth + 1, ancestors, ref count, property.NumberHandling)
                        : Unknown(propertyNullable, "Custom property converters require an explicit mapping shape.");
                    properties.Add(new(property.Name, property.IsRequired, shape));
                }
                return new("Object", nullable, properties);
            }
            if (info.Kind is JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary)
            {
                Type? itemType = null;
                if (info.Kind == JsonTypeInfoKind.Dictionary)
                {
                    var dictionary = type.GetInterfaces().Append(type).FirstOrDefault(candidate => candidate.IsGenericType
                        && (candidate.GetGenericTypeDefinition() == typeof(IDictionary<,>) || candidate.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)));
                    if (dictionary is null || dictionary.GetGenericArguments()[0] != typeof(string))
                        return Unknown(nullable, "Only string-keyed dictionary contracts are supported.");
                    itemType = dictionary.GetGenericArguments()[1];
                }
                else if (type.IsArray) itemType = type.GetElementType();
                else itemType = type.GetInterfaces().Append(type).FirstOrDefault(candidate => candidate.IsGenericType
                    && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0];
                return itemType is null ? Unknown(nullable, "Collection item type is unknown.")
                    : new(info.Kind == JsonTypeInfoKind.Dictionary ? "Dictionary" : "Array", nullable, [],
                        DescribeShape(itemType, options, output, null, depth + 1, ancestors, ref count, effectiveNumberHandling));
            }
            var kind = type == typeof(string) || type == typeof(char) || type == typeof(DateTime) || type == typeof(DateTimeOffset)
                || type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(TimeSpan) || type == typeof(Guid) || type == typeof(Uri) || type == typeof(byte[]) ? "String"
                : type == typeof(bool) ? "Boolean"
                : type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) || type == typeof(int)
                || type == typeof(uint) || type == typeof(long) || type == typeof(ulong) ? "Integer"
                : type == typeof(float) || type == typeof(double) || type == typeof(decimal) ? "Number" : "Unknown";
            if (output && (kind is "Integer" or "Number") && effectiveNumberHandling.HasFlag(JsonNumberHandling.WriteAsString)) kind = "String";
            if (output && (type == typeof(float) || type == typeof(double)) && kind != "String"
                && effectiveNumberHandling.HasFlag(JsonNumberHandling.AllowNamedFloatingPointLiterals))
                return Unknown(nullable, "Named floating-point values may serialize as strings; review the output shape explicitly.");
            return kind == "Unknown" ? Unknown(nullable, "Serializer-controlled or unrecognized scalar shape; review it explicitly.") : new(kind, nullable, []);
        }
        finally { ancestors.Remove(type); }
    }

    private static ModuleDataShape Unknown(bool? nullable, string reason) => new("Unknown", nullable, [], Reason: reason);
}
