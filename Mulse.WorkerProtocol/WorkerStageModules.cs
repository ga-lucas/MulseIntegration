namespace Mulse.WorkerProtocol;

public static class WorkerStageModules
{
    public const string JsonParse = "json-parse";
    public const string FlatFileParse = "flat-file-parse";
    public const string XmlXsdParse = "xml-xsd-parse";
    public const string XmlEnvelopeDebatchParse = "xml-envelope-debatch-parse";

    public const string JsonRender = "json-render";
    public const string XmlRender = "xml-render";
    public const string XmlPartsRender = "xml-parts-render";
    public const string FlatFileRender = "flat-file-render";
    public const string XmlRemoveNamespacesRender = "xml-remove-namespaces-render";
    public const string FlatFileSchemaRender = "flat-file-schema-render";
    public const string XmlChildSelect = "xml-child-select";
    public const string XsltRender = "xslt-render";
    public const string XmlMappingRender = "xml-mapping-render";
    public const string SoapEnvelopeRender = "soap-envelope-render";

    private static readonly HashSet<string> ParseModules = new(StringComparer.OrdinalIgnoreCase)
    {
        JsonParse, FlatFileParse, XmlXsdParse, XmlEnvelopeDebatchParse
    };

    private static readonly HashSet<string> RenderModules = new(StringComparer.OrdinalIgnoreCase)
    {
        JsonRender, XmlRender, XmlPartsRender, FlatFileRender, XmlRemoveNamespacesRender,
        FlatFileSchemaRender, XmlChildSelect, XsltRender, XmlMappingRender, SoapEnvelopeRender
    };

    public static bool SupportsParse(string? moduleId) => moduleId is not null && ParseModules.Contains(moduleId);

    public static bool SupportsRender(string? moduleId) => moduleId is not null && RenderModules.Contains(moduleId);
}
