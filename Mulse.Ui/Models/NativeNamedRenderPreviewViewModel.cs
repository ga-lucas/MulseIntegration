namespace Mulse.Ui.Models;

public sealed record NativeNamedRenderPreviewPayloadViewModel(
    string MessageName, string Name, string Content, string ContentType, Dictionary<string, string> Metadata);

public sealed record NativeNamedRenderPreviewRequestViewModel(
    string FlowJson, string NodeId, IReadOnlyList<NativeNamedRenderPreviewPayloadViewModel> Inputs);

public sealed record NativeNamedRenderPreviewResponseViewModel(
    string NodeId, IReadOnlyList<string> InputMessageNames, string OutputMessageName,
    NativeNamedRenderPreviewPayloadViewModel Output, string ExecutionWarning);
