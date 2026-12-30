using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Xsl;
using Mulse.Modules.Payloads;

namespace Service.Mapping;

internal static class XsltPreviewExecutor
{
    private const int Limit = 1_000_000;
    private static readonly XNamespace Xsl = "http://www.w3.org/1999/XSL/Transform";

    internal static (string Output, string OutputFormat) Transform(string stylesheet, string parametersJson, string sample, ExecutionBudget budget, CancellationToken cancellationToken)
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
            var outputFormat = XsltOutputFormatInspector.Name(outputSettings.OutputMethod);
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

    private static XDocument ReadXml(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = Limit
        });
        var document = XDocument.Load(reader);
        foreach (var element in document.Descendants())
        {
            if (element.Ancestors().Take(128).Count() == 128)
                throw new ArgumentException("Mapping preview XML must not exceed 128 nested elements.");
        }
        return document;
    }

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

    internal sealed class ExecutionBudget(CancellationToken cancellationToken)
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
