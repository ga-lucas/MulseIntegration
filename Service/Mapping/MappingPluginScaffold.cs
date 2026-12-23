using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mulse.Modules.Mapping;

namespace Service.Mapping;

public sealed record MappingPluginScaffoldRequest(string SampleJson, string Namespace, string ClassName, string ModuleId);
public sealed record MappingPluginScaffoldResponse(string Source, string Project, string ArchiveBase64, string FileName, IReadOnlyList<string> Warnings);

/// <summary>Produces editable source only. Never compiles, installs or executes code in the host.</summary>
public static partial class MappingPluginScaffold
{
    public static MappingPluginScaffoldResponse Generate(MappingPluginScaffoldRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.SampleJson is null || request.SampleJson.Length > 1_000_000
            || request.Namespace is null || request.Namespace.Length > 160 || request.Namespace.Split('.').Any(part => !Identifier().IsMatch(part))
            || request.ClassName is null || !Identifier().IsMatch(request.ClassName)
            || request.ModuleId is null || !ModuleId().IsMatch(request.ModuleId))
            throw new ArgumentException("Supply a JSON sample of at most 1000000 characters, valid C# names, and a module id of 1-128 lowercase letters, numbers or hyphens.");
        using var document = JsonDocument.Parse(request.SampleJson);
        RejectDuplicates(document.RootElement);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            if (root.GetArrayLength() != 1) throw new ArgumentException("The sample array must contain exactly one mapped record.");
            root = root[0];
        }
        if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException("Choose one object record or nested object as the plugin input example.");
        var generator = new Generator(token);
        var properties = generator.Properties(root, 0);
        var names = new[] { request.ClassName, "InputData", "OutputData", "MappingJsonContext", "MappingInstaller" };
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length || request.ClassName.StartsWith("NestedData", StringComparison.Ordinal))
            throw new ArgumentException("Choose a plugin class name distinct from the generated contract and installer names.");
        var source = new StringBuilder();
        source.AppendLine("using System.Text.Json;").AppendLine("using System.Text.Json.Nodes;").AppendLine("using System.Text.Json.Serialization;")
            .AppendLine("using Mulse.Modules.Abstractions;").AppendLine("using Mulse.Modules.Execution;").AppendLine("using Mulse.Modules.Pipeline;")
            .AppendLine("using Mulse.Modules.Sdk;").AppendLine().Append("namespace ").Append(string.Join('.', request.Namespace.Split('.').Select(part => "@" + part))).AppendLine(";").AppendLine();
        source.Append("public sealed class @").Append(request.ClassName).AppendLine(" : TypedTransformModule<InputData, OutputData>")
            .AppendLine("{").AppendLine("    protected override JsonSerializerOptions SerializerOptions => MappingJsonContext.Default.Options;")
            .AppendLine("    public override ModuleDescriptor Descriptor { get; } = new(")
            .Append("        ").Append(Literal(request.ModuleId)).Append(", ").Append(Literal(request.ClassName)).AppendLine(", ModuleKind.Transform,")
            .AppendLine("        \"Custom typed mapping of one record or nested value.\");").AppendLine()
            .AppendLine("    protected override Task<OutputData?> TransformAsync(FlowExecutionContext context, InputData input,")
            .AppendLine("        ModuleStepDefinition step, CancellationToken cancellationToken)")
            .AppendLine("    {").AppendLine("        cancellationToken.ThrowIfCancellationRequested();")
            .AppendLine("        return Task.FromResult<OutputData?>(new OutputData")
            .AppendLine("        {");
        foreach (var property in properties) source.Append("            @").Append(property.Identifier).Append(" = input.@").Append(property.Identifier).AppendLine(",");
        source.AppendLine("        });").AppendLine("    }").AppendLine("}").AppendLine();
        WriteType(source, "InputData", properties);
        WriteType(source, "OutputData", properties);
        foreach (var nested in generator.Types) WriteType(source, nested.Name, nested.Properties);
        source.AppendLine("[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = false)]")
            .AppendLine("[JsonSerializable(typeof(InputData))]").AppendLine("[JsonSerializable(typeof(OutputData))]")
            .AppendLine("internal partial class MappingJsonContext : JsonSerializerContext { }").AppendLine()
            .AppendLine("public sealed class MappingInstaller : IModuleInstaller")
            .AppendLine("{").AppendLine("    public void Install(IModuleRegistryBuilder builder)")
            .Append("        => builder.AddTransform<@").Append(request.ClassName).AppendLine(">();").AppendLine("}");
        if (source.Length > 262_144) throw new ArgumentException("Generated source exceeds 262144 characters; select a smaller input structure.");
        const string project = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net11.0</TargetFramework>\n    <ImplicitUsings>enable</ImplicitUsings>\n    <Nullable>enable</Nullable>\n    <CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>\n  </PropertyGroup>\n  <ItemGroup>\n    <ProjectReference Include=\"..\\Mulse.Modules\\Mulse.Modules.csproj\" />\n  </ItemGroup>\n</Project>\n";
        var warnings = new List<string>
        {
            "Sample-derived properties are optional and nullable. Review names, types, nullability, required members and collection cardinality before building.",
            "The starter copies input fields to output. Edit the method and OutputData to implement your mapping; update the package-local JSON context when adding types.",
            "Build outside the service. Adjust the Mulse.Modules project reference, then install and load through the existing operator-controlled module package workflow. Plugins are trusted code, not sandboxed."
        };
        warnings.AddRange(generator.Warnings);
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddFile(archive, request.ClassName + ".cs", source.ToString());
            AddFile(archive, request.ClassName + ".csproj", project);
            AddFile(archive, "README.txt", string.Join(Environment.NewLine, warnings));
        }
        token.ThrowIfCancellationRequested();
        return new(source.ToString(), project, Convert.ToBase64String(buffer.ToArray()), request.ModuleId + ".zip", warnings);
    }

    private static void AddFile(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    private static void WriteType(StringBuilder source, string name, IReadOnlyList<Property> properties)
    {
        source.Append("public sealed class ").AppendLine(name).AppendLine("{");
        foreach (var property in properties)
        {
            source.Append("    [JsonPropertyName(").Append(Literal(property.Name)).AppendLine(")]")
                .Append("    public ").Append(property.Type).Append(" @").Append(property.Identifier).AppendLine(" { get; set; }");
        }
        source.AppendLine("}").AppendLine();
    }

    private static string Literal(string text) => JsonSerializer.Serialize(text);
    private static void RejectDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new ArgumentException("The sample has a duplicate JSON property.");
                RejectDuplicates(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) RejectDuplicates(item);
    }

    private sealed record Property(string Name, string Identifier, string Type);
    private sealed record NestedType(string Name, IReadOnlyList<Property> Properties);
    private sealed class Generator(CancellationToken token)
    {
        private int _count, _nextType;
        public List<NestedType> Types { get; } = [];
        public List<string> Warnings { get; } = [];
        public IReadOnlyList<Property> Properties(JsonElement obj, int depth)
        {
            if (depth > ModuleDataContracts.MaxDepth) throw new ArgumentException("Input shape exceeds eight nested levels.");
            var properties = new List<Property>();
            var identifiers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in obj.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                if (++_count > 256 || property.Name.Length > 4096) throw new ArgumentException("Input shape exceeds 256 properties or a 4096-character property name.");
                var name = new string(property.Name.Select(c => char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_').Take(80).ToArray());
                if (name.Length == 0 || !char.IsAsciiLetter(name[0]) && name[0] != '_') name = "Value" + name;
                if (name is "InputData" or "OutputData" || name.StartsWith("NestedData", StringComparison.Ordinal)) name += "Value";
                var identifier = name; var suffix = 1;
                while (!identifiers.Add(identifier)) identifier = name + (++suffix).ToString(System.Globalization.CultureInfo.InvariantCulture);
                properties.Add(new(property.Name, identifier, TypeFor(property.Value, depth)));
            }
            return properties;
        }
        private string TypeFor(JsonElement value, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > ModuleDataContracts.MaxDepth) throw new ArgumentException("Input shape exceeds eight nested levels.");
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    var name = "NestedData" + (++_nextType).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var properties = Properties(value, depth + 1);
                    Types.Add(new(name, properties)); return name + "?";
                case JsonValueKind.Array:
                    var items = value.EnumerateArray().Where(item => item.ValueKind != JsonValueKind.Null).ToArray();
                    if (items.Length == 0) { WarnUnknown(); return "JsonNode?"; }
                    if (items.Skip(1).Any(item => !SameShape(items[0], item)))
                        throw new ArgumentException("A sample array has heterogeneous or optional item shapes. Review it and provide one representative item shape before generating code.");
                    return "List<" + TypeFor(items[0], depth + 1) + ">?";
                case JsonValueKind.String: return "string?";
                case JsonValueKind.True: case JsonValueKind.False: return "bool?";
                case JsonValueKind.Number:
                    if (value.TryGetInt64(out _)) return "long?";
                    if (value.TryGetDecimal(out _)) return "decimal?";
                    WarnUnknown(); return "JsonNode?";
                default: WarnUnknown(); return "JsonNode?";
            }
        }
        private void WarnUnknown()
        {
            const string warning = "Null-only values, empty arrays and out-of-range numbers use JsonNode? because the sample does not establish a CLR type. Replace these deliberately if a reviewed contract is available.";
            if (!Warnings.Contains(warning)) Warnings.Add(warning);
        }
        private static bool SameShape(JsonElement left, JsonElement right)
        {
            if (left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number)
                return left.TryGetInt64(out _) == right.TryGetInt64(out _);
            if (left.ValueKind is JsonValueKind.True or JsonValueKind.False && right.ValueKind is JsonValueKind.True or JsonValueKind.False) return true;
            if (left.ValueKind != right.ValueKind) return false;
            if (left.ValueKind == JsonValueKind.Object)
            {
                var fields = left.EnumerateObject().ToArray(); var others = right.EnumerateObject().ToDictionary(property => property.Name, StringComparer.Ordinal);
                return fields.Length == others.Count && fields.All(property => others.TryGetValue(property.Name, out var other) && SameShape(property.Value, other.Value));
            }
            if (left.ValueKind == JsonValueKind.Array)
            {
                var items = left.EnumerateArray().Where(item => item.ValueKind != JsonValueKind.Null).ToArray();
                var others = right.EnumerateArray().Where(item => item.ValueKind != JsonValueKind.Null).ToArray();
                if (items.Length == 0 || others.Length == 0) return items.Length == others.Length;
                return items.Skip(1).Concat(others).All(item => SameShape(items[0], item));
            }
            return true;
        }
    }

    [GeneratedRegex("\\A[A-Za-z_][A-Za-z0-9_]{0,79}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
    [GeneratedRegex("\\A[a-z][a-z0-9-]{0,127}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ModuleId();

    public static void MapMappingPluginScaffoldEndpoints(this WebApplication app)
    {
        app.MapPost("/api/flow-designer/mapping-plugin/scaffold", (MappingPluginScaffoldRequest request, HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            try { return Results.Ok(Generate(request, token)); }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            { return Results.Problem(statusCode: 400, title: "Unable to generate mapping plugin", detail: ex.Message); }
        }).WithTags("Designer").WithSummary("Generate an editable, uninstalled typed mapping plugin starter from one non-sensitive object example");
    }
}
