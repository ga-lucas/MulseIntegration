using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Xsl;
using Mulse.CompatibilityPack;
using Mulse.Modules.Execution;
using Mulse.Modules.Mapping;
using Mulse.Modules.Payloads;
using Service.Models;

namespace Service.Mapping;

public static class XmlMapWorkspacePreview
{
    private const int Limit = 1_000_000;
    private static readonly XNamespace Xsl = "http://www.w3.org/1999/XSL/Transform";

    public static XmlMapWorkspaceResponse Evaluate(XmlMapWorkspaceRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Settings is null || request.Settings.Count > 128 || request.Settings.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null)
            || request.Settings.Sum(pair => (long)pair.Key.Length + pair.Value.Length) > 1_048_576)
            throw new ArgumentException("Supply at most 128 settings and 1 MiB of inline map text/settings.");
        if (string.IsNullOrWhiteSpace(request.SampleXml) || request.SampleXml.Length > Limit || request.ExpectedXml?.Length > Limit)
            throw new ArgumentException("Supply synthetic XML input and optional expected XML of at most 1,000,000 characters each.");
        var module = request.Module;
        IReadOnlyDictionary<string, string> settings = request.Settings;
        string? selection = null;
        RequireInlineSettings(settings);
        if (module is "render-dispatch" or "map-dispatch-augment")
        {
            _ = Mulse.Modules.Sdk.ModuleSettingReader.GetRequired(settings, "metadataKey", module);
            var batchMode = settings.GetValueOrDefault("batchMode", "PerPayload");
            if (batchMode is not ("PerPayload" or "PerSelection")) throw new ArgumentException("Renderer input grouping must be PerPayload or PerSelection.");
            var choices = RenderDispatchDefinition.Read(settings.GetValueOrDefault("casesJson", ""));
            selection = request.SelectionValue;
            var choice = choices.SingleOrDefault(choice => string.Equals(choice.Value, selection, StringComparison.Ordinal))
                ?? throw new ArgumentException("Supply an exact, case-sensitive configured selection value. Missing/unknown choices fail; there is no fallback.");
            module = choice.Module;
            settings = choice.Settings;
        }
        RequireInlineSettings(settings);
        var budget = new ExecutionBudget(cancellationToken);
        var context = new FlowExecutionContext("mapping-preview", Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
        string output;
        string? xslt;
        string outputFormat;
        IReadOnlyList<XmlMapStagePreview>? stages = null;
        if (string.Equals(module, RenderPipelineDefinition.ModuleId, StringComparison.OrdinalIgnoreCase))
        {
            (output, stages, outputFormat) = PreviewPipeline(settings, request.SampleXml, budget, context, cancellationToken);
            xslt = null;
        }
        else
        {
            ValidateMap(module, settings);
            var result = TransformMap(module, settings, request.SampleXml, budget, context, cancellationToken);
            (output, xslt, outputFormat) = result;
        }
        bool? matches = null;
        XmlMapWorkspaceComparisonDiagnostics? comparison = null;
        if (!string.IsNullOrWhiteSpace(request.ExpectedXml))
        {
            var result = MappingOutputComparison.Compare(output, outputFormat, request.ExpectedXml, outputFormat, cancellationToken);
            matches = result.Matches;
            comparison = new(result.ActualFormat, result.ExpectedFormat, result.ActualFormatValid,
                result.ExpectedFormatValid, result.FormatsMatch, result.Matches, result.Diagnostic);
        }
        return new(output, xslt, matches, module, selection, stages, comparison);
    }

    private static (string Output, IReadOnlyList<XmlMapStagePreview> Stages, string OutputFormat) PreviewPipeline(
        IReadOnlyDictionary<string, string> settings, string sample, ExecutionBudget budget, FlowExecutionContext context, CancellationToken cancellationToken)
    {
        var stages = RenderPipelineDefinition.Read(settings.GetValueOrDefault("stagesJson", ""));
        for (var index = 0; index < stages.Count; index++)
        {
            try { ValidateMap(stages[index].Module, stages[index].Settings); }
            catch (ArgumentException exception) { throw StageError(index, stages[index].Module, exception); }
        }
        var trace = new List<XmlMapStagePreview>();
        var output = sample;
        var outputFormat = "XML";
        long retainedCharacters = 0;
        for (var index = 0; index < stages.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stage = stages[index];
            try
            {
                budget.ThrowIfStopped();
                if (string.IsNullOrWhiteSpace(output) || output.Length > Limit)
                    throw new ArgumentException("Each pipeline stage input must be nonempty XML of at most 1,000,000 characters.");
                var result = TransformMap(stage.Module, stage.Settings, output, budget, context, cancellationToken);
                output = result.Output;
                outputFormat = result.OutputFormat;
                if (output.Length > Limit) throw new ArgumentException("Pipeline stage output exceeds 1,000,000 characters.");
                retainedCharacters += (long)output.Length + result.Xslt.Length;
                if (retainedCharacters > 4_000_000) throw new ArgumentException("Pipeline preview trace exceeds 4,000,000 characters (stage outputs and stylesheets).");
                trace.Add(new(index + 1, stage.Module, output, result.Xslt));
            }
            catch (ArgumentException exception) { throw StageError(index, stage.Module, exception); }
        }
        return (output, trace, outputFormat);
    }

    private static ArgumentException StageError(int index, string module, ArgumentException exception)
        => new($"Pipeline stage {index + 1} ({module}) failed: {exception.Message} No partial pipeline result was returned; saved settings are unchanged.", exception);

    private static void ValidateMap(string module, IReadOnlyDictionary<string, string> settings)
    {
        RequireInlineSettings(settings);
        if (string.Equals(module, "xml-mapping-render", StringComparison.OrdinalIgnoreCase)) return;
        if (!string.Equals(module, "xslt-render", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Isolated mapping preview supports only visual XML maps and inline XSLT, individually or in ordered pipelines. Plugin renderers, nested pipelines and dispatch stages are not invoked.");
        if (!string.IsNullOrWhiteSpace(settings.GetValueOrDefault("xsltPath")))
            throw new ArgumentException("Preview does not read Service files. Paste the stylesheet into a separate inline preview copy; the saved path is preserved.");
    }

    private static (string Output, string Xslt, string OutputFormat) TransformMap(string module, IReadOnlyDictionary<string, string> settings,
        string sample, ExecutionBudget budget, FlowExecutionContext context, CancellationToken cancellationToken)
    {
        budget.ThrowIfStopped();
        if (string.Equals(module, "xml-mapping-render", StringComparison.OrdinalIgnoreCase))
        {
            var engine = new XmlMappingEngine(settings.GetValueOrDefault("mappingJson", ""), timeProvider: null, allowStubs: false, executionContext: context);
            var output = engine.Transform(sample, Limit, cancellationToken);
            budget.ThrowIfStopped();
            return (output, engine.Xslt, "XML");
        }
        var xslt = settings.GetValueOrDefault("xsltText", "");
        var transformed = TransformXslt(xslt, settings.GetValueOrDefault("parametersJson", "{}"), sample, budget, cancellationToken);
        return (transformed.Output, xslt, transformed.OutputFormat);
    }

    private static void RequireInlineSettings(IReadOnlyDictionary<string, string> settings)
    {
        if (settings.Any(pair => Service.ConfigValues.ConfigValueResolver.TokenPattern().IsMatch(pair.Value)))
            throw new ArgumentException("Preview never resolves config/secret references. Use a separate synthetic inline copy; saved settings were not changed.");
    }

    private static XDocument ReadXml(string xml, bool ignoreWhitespace = false)
    {
        using var reader = XmlReader.Create(new StringReader(xml), ReaderSettings(ignoreWhitespace));
        var document = XDocument.Load(reader);
        foreach (var element in document.Descendants())
        {
            if (element.Ancestors().Take(128).Count() == 128)
                throw new ArgumentException("Mapping preview XML must not exceed 128 nested elements.");
        }
        return document;
    }

    private static XmlReaderSettings ReaderSettings(bool ignoreWhitespace = false) => new()
    {
        DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = Limit, IgnoreWhitespace = ignoreWhitespace
    };

    public static string InspectXsltOutputFormat(string stylesheet)
    {
        if (string.IsNullOrWhiteSpace(stylesheet) || stylesheet.Length > 1_048_576)
            throw new ArgumentException("Inline XSLT is required and limited to 1,048,576 characters.");
        try
        {
            var transform = new XslCompiledTransform();
            using var reader = XmlReader.Create(new StringReader(stylesheet), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1_048_576
            });
            transform.Load(reader, XsltSettings.Default, stylesheetResolver: null);
            var outputSettings = transform.OutputSettings ?? throw new InvalidOperationException("Compiled XSLT has no output settings.");
            return OutputFormatName(outputSettings.OutputMethod);
        }
        catch (Exception exception) when (exception is XmlException or XsltException)
        {
            throw new ArgumentException("Unable to inspect inline XSLT output method: " + exception.Message, exception);
        }
    }

    private static (string Output, string OutputFormat) TransformXslt(string stylesheet, string parametersJson, string sample, ExecutionBudget budget, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(stylesheet) || stylesheet.Length > Limit) throw new ArgumentException("Inline XSLT is required and limited to 1,000,000 characters.");
        try
        {
            var document = ReadXml(stylesheet);
            var root = document.Root;
            if (root is null || root.Name != Xsl + "stylesheet" && root.Name != Xsl + "transform" || root.Attribute("version")?.Value != "1.0")
                throw new ArgumentException("Preview requires an XSLT 1.0 stylesheet.");
            var blocked = document.Descendants().FirstOrDefault(element => element.Name == Xsl + "include" || element.Name == Xsl + "import"
                || element.Name == Xsl + "apply-imports" || element.Name == XName.Get("script", "urn:schemas-microsoft-com:xslt"));
            if (blocked is not null) throw new ArgumentException($"Isolated preview does not support '{blocked.Name.LocalName}'. The original XSLT is preserved; use an independently isolated integration test for this stylesheet.");
            var budgetNamespace = InstrumentTemplates(document);
            budget.ThrowIfStopped();
            var transform = new XslCompiledTransform();
            using (var reader = document.CreateReader()) transform.Load(reader, XsltSettings.Default, stylesheetResolver: null);
            budget.ThrowIfStopped();
            var arguments = new XsltArgumentList();
            arguments.AddExtensionObject(budgetNamespace, budget);
            var parameters = JsonNode.Parse(string.IsNullOrWhiteSpace(parametersJson) ? "{}" : parametersJson) as JsonObject
                ?? throw new ArgumentException("Parameters JSON must be an object.");
            foreach (var parameter in parameters)
                arguments.AddParam(parameter.Key, "", JsonPayloadNavigator.ExtractScalarText(parameter.Value) ?? "");
            using var input = ReadXml(sample).CreateReader();
            using var output = new BoundedWriter(cancellationToken);
            var outputSettings = transform.OutputSettings ?? throw new InvalidOperationException("Compiled XSLT has no output settings.");
            var outputFormat = OutputFormatName(outputSettings.OutputMethod);
            using (var writer = XmlWriter.Create(output, outputSettings)) transform.Transform(input, arguments, writer);
            budget.ThrowIfStopped();
            return (output.ToString(), outputFormat);
        }
        catch (Exception exception) when (exception is XmlException or XsltException or JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ArgumentException("Unable to preview XSLT: " + (budget.Failure ?? exception.Message), exception);
        }
    }

    private static string OutputFormatName(XmlOutputMethod method) => method switch
    {
        XmlOutputMethod.Xml => "XML",
        XmlOutputMethod.Html => "HTML",
        XmlOutputMethod.Text => "Text",
        XmlOutputMethod.AutoDetect => "AutoDetect",
        _ => "Unknown"
    };

    private static string InstrumentTemplates(XDocument document)
    {
        var root = document.Root!;
        // The private namespace cannot be referenced by the supplied stylesheet. Only this in-memory copy is instrumented.
        var suffix = Guid.NewGuid().ToString("N");
        var prefix = "mulsePreview" + suffix;
        var ns = "urn:mulse:xslt-preview-budget:" + suffix;
        root.Add(new XAttribute(XNamespace.Xmlns + prefix, ns));
        var excluded = root.Attribute("exclude-result-prefixes");
        root.SetAttributeValue("exclude-result-prefixes", string.IsNullOrWhiteSpace(excluded?.Value) ? prefix : excluded.Value + " " + prefix);
        XElement Guard(string method) => new(Xsl + "if", new XAttribute("test", $"not({prefix}:{method}())"),
            new XElement(Xsl + "message", new XAttribute("terminate", "yes"), "XSLT preview execution limit exceeded."));
        foreach (var element in document.Descendants().ToArray())
        {
            if (element.Name == Xsl + "call-template" || element.Name == Xsl + "apply-templates")
            {
                element.AddBeforeSelf(Guard("Enter"));
                element.AddAfterSelf(Guard("Exit"));
            }
            else if (element.Name == Xsl + "template" || element.Name == Xsl + "for-each")
            {
                var declarations = element.Name == Xsl + "template" ? Xsl + "param" : Xsl + "sort";
                var lastDeclaration = element.Elements(declarations).LastOrDefault();
                if (lastDeclaration is not null) lastDeclaration.AddAfterSelf(Guard("Check"));
                else element.AddFirst(Guard("Check"));
            }
        }
        return ns;
    }

    private sealed class ExecutionBudget(CancellationToken cancellationToken)
    {
        private readonly Stopwatch _elapsed = Stopwatch.StartNew();
        private int _steps, _depth;
        public string? Failure { get; private set; }
        public void ThrowIfStopped()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_elapsed.Elapsed >= TimeSpan.FromSeconds(5)) Fail("XSLT preview exceeded its 5-second cooperative time limit.");
        }
        public bool Check()
        {
            ThrowIfStopped();
            if (++_steps > 10_000) Fail("XSLT preview exceeded 10,000 execution checkpoints (template calls, template entries and loop iterations).");
            return true;
        }
        public bool Enter()
        {
            Check();
            if (++_depth > 64) Fail("XSLT preview exceeded 64 nested template calls. Check for non-terminating recursion.");
            return true;
        }
        public bool Exit() { ThrowIfStopped(); _depth--; return true; }
        private void Fail(string message) { Failure = message; throw new ArgumentException(message); }
    }

    private sealed class BoundedWriter(CancellationToken cancellationToken) : StringWriter
    {
        private void Check(int additional)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GetStringBuilder().Length + (long)additional > Limit) throw new ArgumentException("Mapping preview output exceeds 1,000,000 characters.");
        }
        public override void Write(char value) { Check(1); base.Write(value); }
        public override void Write(string? value) { Check(value?.Length ?? 0); base.Write(value); }
        public override void Write(char[] buffer, int index, int count) { Check(count); base.Write(buffer, index, count); }
        public override void Write(ReadOnlySpan<char> buffer) { Check(buffer.Length); base.Write(buffer); }
    }
}
