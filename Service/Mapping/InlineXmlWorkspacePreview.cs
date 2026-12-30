using Mulse.Modules.Mapping;
using Service.Models;
using ExecutionBudget = Service.Mapping.XsltPreviewExecutor.ExecutionBudget;

namespace Service.Mapping;

public static class InlineXmlWorkspacePreview
{
    internal delegate (string Output, string Xslt, string OutputFormat) LegacyMapTransform(
        IReadOnlyDictionary<string, string> settings, string sample, ExecutionBudget budget, CancellationToken cancellationToken);

    private const int Limit = 1_000_000;

    public static XmlMapWorkspaceResponse Evaluate(XmlMapWorkspaceRequest request, CancellationToken cancellationToken)
        => Evaluate(request, cancellationToken, null);

    internal static XmlMapWorkspaceResponse Evaluate(XmlMapWorkspaceRequest request, CancellationToken cancellationToken, LegacyMapTransform? legacyTransform)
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
        string output;
        string? xslt;
        string outputFormat;
        IReadOnlyList<XmlMapStagePreview>? stages = null;
        if (string.Equals(module, RenderPipelineDefinition.ModuleId, StringComparison.OrdinalIgnoreCase))
        {
            (output, stages, outputFormat) = PreviewPipeline(settings, request.SampleXml, budget, legacyTransform, cancellationToken);
            xslt = null;
        }
        else
        {
            ValidateMap(module, settings, legacyTransform);
            var result = TransformMap(module, settings, request.SampleXml, budget, legacyTransform, cancellationToken);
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
        IReadOnlyDictionary<string, string> settings, string sample, ExecutionBudget budget, LegacyMapTransform? legacyTransform, CancellationToken cancellationToken)
    {
        var stages = RenderPipelineDefinition.Read(settings.GetValueOrDefault("stagesJson", ""));
        for (var index = 0; index < stages.Count; index++)
        {
            try { ValidateMap(stages[index].Module, stages[index].Settings, legacyTransform); }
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
                var result = TransformMap(stage.Module, stage.Settings, output, budget, legacyTransform, cancellationToken);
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

    private static void ValidateMap(string module, IReadOnlyDictionary<string, string> settings, LegacyMapTransform? legacyTransform)
    {
        RequireInlineSettings(settings);
        if (string.Equals(module, "xml-mapping-render", StringComparison.OrdinalIgnoreCase))
        {
            if (legacyTransform is not null) return;
            throw new ArgumentException("Legacy XML maps are not supported by the inline XSLT preview.");
        }
        if (!string.Equals(module, "xslt-render", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(legacyTransform is null
                ? "Isolated mapping preview supports only inline XSLT, individually or in ordered pipelines. Plugin renderers, nested pipelines and dispatch stages are not invoked."
                : "Isolated mapping preview supports only visual XML maps and inline XSLT, individually or in ordered pipelines. Plugin renderers, nested pipelines and dispatch stages are not invoked.");
        if (!string.IsNullOrWhiteSpace(settings.GetValueOrDefault("xsltPath")))
            throw new ArgumentException("Preview does not read Service files. Paste the stylesheet into a separate inline preview copy; the saved path is preserved.");
    }

    private static (string Output, string Xslt, string OutputFormat) TransformMap(string module, IReadOnlyDictionary<string, string> settings,
        string sample, ExecutionBudget budget, LegacyMapTransform? legacyTransform, CancellationToken cancellationToken)
    {
        budget.ThrowIfStopped();
        if (string.Equals(module, "xml-mapping-render", StringComparison.OrdinalIgnoreCase))
            return legacyTransform!(settings, sample, budget, cancellationToken);
        var xslt = settings.GetValueOrDefault("xsltText", "");
        var transformed = XsltPreviewExecutor.Transform(xslt, settings.GetValueOrDefault("parametersJson", "{}"), sample, budget, cancellationToken);
        return (transformed.Output, xslt, transformed.OutputFormat);
    }

    private static void RequireInlineSettings(IReadOnlyDictionary<string, string> settings)
    {
        if (settings.Any(pair => Service.ConfigValues.ConfigValueResolver.TokenPattern().IsMatch(pair.Value)))
            throw new ArgumentException("Preview never resolves config/secret references. Use a separate synthetic inline copy; saved settings were not changed.");
    }
}
