namespace Mulse.Ui.Models;

public sealed class StructuredXmlShapeViewModel
{
    public int Version { get; set; } = 1;
    public StructuredXmlElementViewModel? Root { get; set; }
}

public sealed class StructuredXmlElementViewModel
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public bool Repeat { get; set; }
    public bool EmitEmpty { get; set; }
    public string Missing { get; set; } = "Error";
    public string Null { get; set; } = "Error";
    public List<StructuredXmlAttributeViewModel> Attributes { get; set; } = [];
    public StructuredXmlValueViewModel? Text { get; set; }
    public List<StructuredXmlElementViewModel> Children { get; set; } = [];
}

public class StructuredXmlValueViewModel
{
    public string Path { get; set; } = string.Empty;
    public string Missing { get; set; } = "Error";
    public string Null { get; set; } = "Error";
}

public sealed class StructuredXmlAttributeViewModel : StructuredXmlValueViewModel
{
    public string Name { get; set; } = string.Empty;
}

public sealed record StructuredXmlShapeRequestViewModel(string ShapeJson, string? SampleJson);
public sealed record StructuredXmlShapeResponseViewModel(string? OutputXml);
