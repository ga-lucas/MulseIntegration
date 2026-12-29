using System.Text.Json;
using Mulse.Ui.Models;

namespace Mulse.Ui.Components.Pages;

public partial class Designer
{
    private const string ParsedMapModuleId = "parsed-data-map-augment";
    private static bool IsParsedMappingNode(FlowNode node) => node.Stage == NodeStage.Augment && node.ModuleId == ParsedMapModuleId;
    private static string MappingInventoryDescription(FlowNode node)
    {
        if (IsParsedMappingNode(node)) return "graphical parsed-data editor";
        if (IsNativeAugment(node)) return "native statement and shared-choice owners; message bindings remain in Augment";
        return node.ModuleId switch
        {
            "xml-mapping-render" => "existing compatibility XML map; use the structured XML map for new XML-to-XML work",
            "structured-xml-map-render" => "shared structured-data XML map with graphical source mapping and output shape",
            "xslt-render" => "source-authoritative XSLT; supported inline fields require proposal review",
            "structured-xml-shape-render" => "guided structured XML output shape",
            "render-dispatch" or "map-dispatch-augment" => "renderer choices and nested maps; preview support depends on the selected backend",
            "render-pipeline" => "ordered renderer stages and nested maps; preview supports a restricted subset",
            "odx-program-augment" => "read-only ODX source inventory with configured choice and send-pipeline editors; navigation does not validate bindings",
            _ => "unsupported mapping module; read-only"
        };
    }
    private IReadOnlyList<ParsedMappingSourceViewModel> ParsedMappingSources => ParseNodes
        .Select(node => new ParsedMappingSourceViewModel(node.GraphId, node.ModuleId, node.Settings, node.Id)).ToArray();
    private IReadOnlyList<ParsedDataUpstreamStepViewModel> ParsedMappingUpstream(FlowNode owner) => AugmentNodes
        .TakeWhile(node => !ReferenceEquals(node, owner))
        .Select(node => new ParsedDataUpstreamStepViewModel(node.ModuleId, node.Settings, node.Id)).ToArray();

    private void AddParsedDataMapping() => AddParsedDataMappingAt(null, null);

    private void AddParsedDataMappingAt(double? x, double? y)
    {
        if (FindCatalogModule(ParsedMapModuleId) is null)
        {
            _errorMessage = "Refresh modules after updating the Service to add Map parsed data.";
            return;
        }
        var selectedSource = SelectedNode?.Stage == NodeStage.Parse ? SelectedNode : AugmentNodes.Count == 0 && ParseNodes.Count == 1 ? ParseNodes[0] : null;
        var node = CreateNode(NodeStage.Augment, ParsedMapModuleId,
            new Dictionary<string, string>
            {
                ["mappingJson"] = JsonSerializer.Serialize(new ParsedDataMapViewModel(), JsonOptions),
                ["inputFormat"] = "Auto", ["sourceId"] = selectedSource?.GraphId ?? ""
            }, order: AugmentNodes.Count == 0 ? 0 : AugmentNodes.Max(node => node.Order) + 1);
        if (x.HasValue && y.HasValue) { node.X = x.Value; node.Y = y.Value; }
        else AutoLayout();
        _selectedNodeId = node.Id;
        OpenMappingDesigner(node);
        _statusMessage = "Added Map parsed data. Define or discover fields, connect them, then choose a renderer and delivery route. Save the flow to persist the map.";
    }
}
