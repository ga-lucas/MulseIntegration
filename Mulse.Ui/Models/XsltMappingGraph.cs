namespace Mulse.Ui.Models;

public sealed record XsltMappingCanvasNode(int Index, int? ParentIndex, int Depth, string Label, int Line,
    int Y, int Height, IReadOnlyList<XsltVisualFieldViewModel> Fields)
{
    public int X => 560 + Math.Min(Depth, 8) * 18;
}

public static class XsltMappingGraph
{
    public const int Width = 1080;

    public static IReadOnlyList<XsltMappingCanvasNode> Build(XsltVisualProposalResponseViewModel analysis)
    {
        var fields = analysis.Classification == "FullySupported"
            ? analysis.Fields.ToLookup(field => field.NodeIndex)
            : Array.Empty<XsltVisualFieldViewModel>().ToLookup(field => field.NodeIndex);
        var nodes = new List<XsltMappingCanvasNode>();
        var ancestors = new Stack<XsltMappingCanvasNode>();
        var y = 56;
        for (var index = 0; index < analysis.Outline.Count; index++)
        {
            var outline = analysis.Outline[index];
            while (ancestors.TryPeek(out var ancestor) && ancestor.Depth >= outline.Depth) ancestors.Pop();
            var attached = fields[index].ToArray();
            var height = Math.Max(72, attached.Length * 72);
            var node = new XsltMappingCanvasNode(index, ancestors.TryPeek(out var parent) ? parent.Index : null,
                outline.Depth, outline.Label, outline.Line, y, height, attached);
            nodes.Add(node);
            ancestors.Push(node);
            y += height + 20;
        }
        return nodes;
    }

    public static IReadOnlyList<XsltMappingCanvasNode> Focus(IReadOnlyList<XsltMappingCanvasNode> nodes, int? index)
    {
        if (index is null) return nodes;
        ArgumentOutOfRangeException.ThrowIfNegative(index.Value);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index.Value, nodes.Count);
        var root = nodes[index.Value];
        var ancestors = Ancestors(nodes, index.Value);
        var end = index.Value + 1;
        while (end < nodes.Count && nodes[end].Depth > root.Depth) end++;
        var visible = new List<XsltMappingCanvasNode>();
        var y = 56;
        foreach (var node in nodes.Where(node => ancestors.Contains(node.Index) || node.Index > index.Value && node.Index < end))
        {
            visible.Add(node with { Y = y });
            y += node.Height + 20;
        }
        return visible;
    }

    public static IReadOnlySet<int> Ancestors(IReadOnlyList<XsltMappingCanvasNode> nodes, int index)
    {
        var result = new HashSet<int>();
        for (int? current = index; current is { } position && position >= 0 && position < nodes.Count; current = nodes[position].ParentIndex)
            if (!result.Add(position)) break;
        return result;
    }
}
