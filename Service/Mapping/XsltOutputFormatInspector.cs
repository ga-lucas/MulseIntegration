using System.Xml;
using System.Xml.Xsl;

namespace Service.Mapping;

internal static class XsltOutputFormatInspector
{
    internal static string Inspect(string stylesheet)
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
            return Name(outputSettings.OutputMethod);
        }
        catch (Exception exception) when (exception is XmlException or XsltException)
        {
            throw new ArgumentException("Unable to inspect inline XSLT output method: " + exception.Message, exception);
        }
    }

    internal static string Name(XmlOutputMethod method) => method switch
    {
        XmlOutputMethod.Xml => "XML",
        XmlOutputMethod.Html => "HTML",
        XmlOutputMethod.Text => "Text",
        XmlOutputMethod.AutoDetect => "AutoDetect",
        _ => "Unknown"
    };
}
