using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Mulse.Ui.Models;
using Mulse.ServiceDefaults.Security;

namespace Mulse.Ui.Services;

public sealed class MulseApiClient(HttpClient httpClient, IHttpClientFactory? clientFactory = null, IUserCopilotCredential? copilotCredential = null) : IMulseApiClient
{
    public Task<IReadOnlyList<ModuleViewModel>> GetModulesAsync(CancellationToken cancellationToken)
        => GetListAsync<ModuleViewModel>("/api/modules", cancellationToken);

    public async Task<ModuleDataContractResponseViewModel> GetModuleDataContractAsync(string moduleId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"/api/modules/{Uri.EscapeDataString(moduleId)}/data-contract", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ModuleDataContractResponseViewModel>(response, cancellationToken, "module data contract").ConfigureAwait(false);
    }

    public async Task<MappingPluginScaffoldResponseViewModel> GenerateMappingPluginAsync(MappingPluginScaffoldRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/mapping-plugin/scaffold", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<MappingPluginScaffoldResponseViewModel>(response, cancellationToken, "mapping plugin source").ConfigureAwait(false);
    }

    public Task<IReadOnlyList<ModulePackageViewModel>> GetModulePackagesAsync(CancellationToken cancellationToken)
        => GetListAsync<ModulePackageViewModel>("/api/module-packages", cancellationToken);

    public Task<IReadOnlyList<FlowViewModel>> GetFlowsAsync(CancellationToken cancellationToken)
        => GetListAsync<FlowViewModel>("/api/flows", cancellationToken);

    public async Task<FlowViewModel> GetFlowAsync(string flowId, CancellationToken cancellationToken)
    {
        return await httpClient.GetFromJsonAsync<FlowViewModel>($"/api/flows/{Uri.EscapeDataString(flowId)}", cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The API returned an empty flow response.");
    }

    public async Task<IReadOnlyList<FlowCheckpointViewModel>> GetFlowCheckpointsAsync(string flowId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"/api/flows/{Uri.EscapeDataString(flowId)}/checkpoints", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowCheckpointViewModel[]>(response, cancellationToken, "checkpoint response").ConfigureAwait(false);
    }

    private static string QuarantineUrl(string flowId, string id)
        => $"/api/quarantine/{Uri.EscapeDataString(flowId)}/{Uri.EscapeDataString(id)}";

    public async Task<IReadOnlyList<RoutingQuarantineViewModel>> GetRoutingQuarantineAsync(CancellationToken cancellationToken, int skip = 0)
    {
        using var response = await httpClient.GetAsync("/api/quarantine/?skip=" + skip, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<RoutingQuarantineViewModel[]>(response, cancellationToken, "routing quarantine list").ConfigureAwait(false);
    }

    public async Task<RoutingQuarantineDetailViewModel> GetRoutingQuarantineDetailAsync(string flowId, string id, bool includePayload, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(QuarantineUrl(flowId, id) + "?includePayload=" + includePayload.ToString().ToLowerInvariant(), cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<RoutingQuarantineDetailViewModel>(response, cancellationToken, "routing quarantine detail").ConfigureAwait(false);
    }

    public async Task<RoutingQuarantinePreviewViewModel> PreviewRoutingQuarantineAsync(string flowId, string id, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync(QuarantineUrl(flowId, id) + "/preview", null, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<RoutingQuarantinePreviewViewModel>(response, cancellationToken, "routing quarantine preview").ConfigureAwait(false);
    }

    public async Task<FlowRunViewModel> ResolveRoutingQuarantineAsync(string flowId, string id, RoutingQuarantineActionViewModel action, bool discard, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(QuarantineUrl(flowId, id) + (discard ? "/discard" : "/release"), action, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowRunViewModel>(response, cancellationToken, "routing quarantine resolution").ConfigureAwait(false);
    }

    public async Task PurgeRoutingQuarantineAsync(string flowId, string id, RoutingQuarantineActionViewModel action, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(QuarantineUrl(flowId, id) + "/purge", action, cancellationToken).ConfigureAwait(false);
        var result = await ReadRequiredAsync<Dictionary<string, bool>>(response, cancellationToken, "quarantine audit purge").ConfigureAwait(false);
        if (!result.GetValueOrDefault("purged")) throw new InvalidOperationException("The API did not confirm the audit purge.");
    }

    public async Task<IReadOnlyList<HistoryExecutionViewModel>> GetHistoryExecutionsAsync(string? flowId, CancellationToken cancellationToken)
    {
        var url = "/api/history/executions?take=50";
        if (!string.IsNullOrWhiteSpace(flowId))
        {
            url += $"&flowId={Uri.EscapeDataString(flowId.Trim())}";
        }

        using var response = await httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<HistoryExecutionViewModel[]>(response, cancellationToken, "execution history").ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HistoryExecutionViewModel>> GetRecentExecutionsAsync(int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(take, 200);
        using var response = await httpClient.GetAsync($"/api/history/executions?take={take}", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<HistoryExecutionViewModel[]>(response, cancellationToken, "execution history").ConfigureAwait(false);
    }

    public async Task<HistoryExecutionDetailViewModel> GetHistoryExecutionAsync(string executionId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"/api/history/executions/{Uri.EscapeDataString(executionId)}", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<HistoryExecutionDetailViewModel>(response, cancellationToken, "execution history detail").ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HistoryMessageViewModel>> GetHistoryMessagesAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync("/api/history/messages?take=50", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<HistoryMessageViewModel[]>(response, cancellationToken, "inbox history").ConfigureAwait(false);
    }

    public async Task<HistoryMessagePayloadViewModel> GetHistoryMessagePayloadAsync(Guid messageId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"/api/history/messages/{messageId:D}", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<HistoryMessagePayloadViewModel>(response, cancellationToken, "message payload").ConfigureAwait(false);
    }

    public async Task ConfirmHistoryDeliveryAsync(string executionId, Guid deliveryId, string confirmation, string evidence, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"/api/history/executions/{Uri.EscapeDataString(executionId)}/deliveries/{deliveryId:D}/confirm-delivered",
            new { confirmation, evidence }, cancellationToken).ConfigureAwait(false);
        var result = await ReadRequiredAsync<Dictionary<string, bool>>(response, cancellationToken, "delivery confirmation").ConfigureAwait(false);
        if (!result.TryGetValue("confirmed", out var confirmed) || !confirmed)
        {
            throw new InvalidOperationException("The API did not confirm the delivery.");
        }
    }

    public async Task CloseHistoryExecutionAsync(string executionId, string confirmation, string evidence, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"/api/history/executions/{Uri.EscapeDataString(executionId)}/close",
            new { confirmation, evidence }, cancellationToken).ConfigureAwait(false);
        var result = await ReadRequiredAsync<Dictionary<string, bool>>(response, cancellationToken, "held execution closure").ConfigureAwait(false);
        if (!result.TryGetValue("closed", out var closed) || !closed)
        {
            throw new InvalidOperationException("The API did not close the execution.");
        }
    }

    public async Task<FlowViewModel> CreateFlowAsync(CreateFlowRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flows", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowViewModel>(response, cancellationToken, "created flow response").ConfigureAwait(false);
    }

    public async Task<FlowViewModel> UpdateFlowAsync(UpdateFlowRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PutAsJsonAsync($"/api/flows/{Uri.EscapeDataString(request.Id)}", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowViewModel>(response, cancellationToken, "updated flow response").ConfigureAwait(false);
    }

    public async Task<FlowDesignAnalysisViewModel> AnalyzeFlowDesignAsync(FlowDesignAnalysisRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/analyze", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowDesignAnalysisViewModel>(response, cancellationToken, "flow design analysis response").ConfigureAwait(false);
    }

    public async Task<ParsedDataInspectionViewModel> InspectParsedDataAsync(ParsedDataSampleRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/parsed-mapping/inspect", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ParsedDataInspectionViewModel>(response, cancellationToken, "parsed-data fields").ConfigureAwait(false);
    }

    public async Task<ParsedDataPreviewViewModel> PreviewParsedDataMappingAsync(ParsedDataPreviewRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/parsed-mapping/preview", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ParsedDataPreviewViewModel>(response, cancellationToken, "parsed-data mapping preview").ConfigureAwait(false);
    }

    public async Task<StructuredXmlShapeResponseViewModel> CheckStructuredXmlShapeAsync(StructuredXmlShapeRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/structured-xml-shape/check", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<StructuredXmlShapeResponseViewModel>(response, cancellationToken, "structured XML shape").ConfigureAwait(false);
    }

    public async Task<XmlMappingPreviewViewModel> PreviewXmlMappingAsync(XmlMappingPreviewRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/xml-mapping/preview", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<XmlMappingPreviewViewModel>(response, cancellationToken, "XML mapping preview").ConfigureAwait(false);
    }

    public async Task<XsltVisualProposalResponseViewModel> AnalyzeXsltVisualProposalAsync(XsltVisualProposalRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/xslt/visual-proposal", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<XsltVisualProposalResponseViewModel>(response, cancellationToken, "XSLT visual proposal").ConfigureAwait(false);
    }

    public async Task<XsltStructuralAnalysisResponseViewModel> AnalyzeXsltStructureAsync(XsltStructuralAnalysisRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/xslt/structure/analyze", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<XsltStructuralAnalysisResponseViewModel>(response, cancellationToken, "XSLT structural analysis").ConfigureAwait(false);
    }

    public async Task<XsltStructuralAppendResponseViewModel> ProposeXsltAppendAsync(XsltStructuralAppendRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/xslt/structure/append", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<XsltStructuralAppendResponseViewModel>(response, cancellationToken, "XSLT structural proposal").ConfigureAwait(false);
    }

    public async Task<XsltStructuralAppendResponseViewModel> ProposeXsltRemoveAsync(XsltStructuralRemoveRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/xslt/structure/remove", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<XsltStructuralAppendResponseViewModel>(response, cancellationToken, "XSLT structural removal proposal").ConfigureAwait(false);
    }

    public async Task<XsltStructuralAppendResponseViewModel> ProposeXsltConnectAsync(XsltStructuralConnectRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/xslt/structure/connect", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<XsltStructuralAppendResponseViewModel>(response, cancellationToken, "XSLT schema-field connection proposal").ConfigureAwait(false);
    }

    public async Task<XsltStructuralAppendResponseViewModel> ProposeXsltReorderAsync(XsltStructuralReorderRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/xslt/structure/reorder", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<XsltStructuralAppendResponseViewModel>(response, cancellationToken, "XSLT structural reorder proposal").ConfigureAwait(false);
    }

    public async Task<XsltStructuralAppendResponseViewModel> ProposeXsltRepeatAsync(XsltStructuralRepeatRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/xslt/structure/repeat", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<XsltStructuralAppendResponseViewModel>(response, cancellationToken, "XSLT structural repeat proposal").ConfigureAwait(false);
    }

    public async Task<XmlMappingCompiledViewModel> CompileXmlMappingAsync(XmlMappingCompileRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/xml-mapping/compile", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<XmlMappingCompiledViewModel>(response, cancellationToken, "compiled XML mapping").ConfigureAwait(false);
    }

    public async Task<XmlMapWorkspaceResponseViewModel> PreviewXmlMapWorkspaceAsync(XmlMapWorkspaceRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/maps/preview", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<XmlMapWorkspaceResponseViewModel>(response, cancellationToken, "XML map workspace preview").ConfigureAwait(false);
    }

    public async Task<NativeFlowTestResponseViewModel> TestNativeFlowAsync(NativeFlowTestRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/native/test", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<NativeFlowTestResponseViewModel>(response, cancellationToken, "native test result").ConfigureAwait(false);
    }

    public async Task<NativeNamedRenderPreviewResponseViewModel> PreviewNativeNamedRenderAsync(NativeNamedRenderPreviewRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/native/named-render-preview", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<NativeNamedRenderPreviewResponseViewModel>(response, cancellationToken, "native named-message renderer preview").ConfigureAwait(false);
    }

    public async Task<NativeFlowCompareResponseViewModel> CompareNativeFlowAsync(NativeFlowCompareRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/native/compare", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<NativeFlowCompareResponseViewModel>(response, cancellationToken, "comparison result").ConfigureAwait(false);
    }

    private const string ScenarioRoot = "/api/flow-designer/native/compare/scenarios";

    public async Task<IReadOnlyList<ComparisonScenarioSummaryViewModel>> ListComparisonScenariosAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(ScenarioRoot, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<List<ComparisonScenarioSummaryViewModel>>(response, cancellationToken, "scenario list").ConfigureAwait(false);
    }

    public async Task<ComparisonScenarioViewModel> GetComparisonScenarioAsync(string id, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"{ScenarioRoot}/{Uri.EscapeDataString(id)}", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ComparisonScenarioViewModel>(response, cancellationToken, "scenario").ConfigureAwait(false);
    }

    public async Task<ComparisonScenarioSummaryViewModel> SaveComparisonScenarioAsync(SaveComparisonScenarioRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(ScenarioRoot, request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ComparisonScenarioSummaryViewModel>(response, cancellationToken, "saved scenario").ConfigureAwait(false);
    }

    public async Task DeleteComparisonScenarioAsync(string id, CancellationToken cancellationToken)
    {
        using var response = await httpClient.DeleteAsync($"{ScenarioRoot}/{Uri.EscapeDataString(id)}", cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(problem?.Detail ?? problem?.Title ?? $"The API returned status code {(int)response.StatusCode}.");
        }
    }

    public async Task<NativeFlowCompareResponseViewModel> RunComparisonScenarioAsync(string id, string flowJson, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"{ScenarioRoot}/{Uri.EscapeDataString(id)}/run", new { FlowJson = flowJson }, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<NativeFlowCompareResponseViewModel>(response, cancellationToken, "comparison result").ConfigureAwait(false);
    }

    public async Task<ConditionPreviewResponseViewModel> PreviewConditionsAsync(ConditionPreviewRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/conditions/preview", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ConditionPreviewResponseViewModel>(response, cancellationToken, "condition preview").ConfigureAwait(false);
    }

    public async Task<FlowExplanationViewModel> ExplainNativeFlowAsync(string flowJson, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/assist/explain/flow", new { FlowJson = flowJson }, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowExplanationViewModel>(response, cancellationToken, "flow explanation").ConfigureAwait(false);
    }

    public async Task<NodeExplanationViewModel> ExplainNativeNodeAsync(string flowJson, string nodeId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/assist/explain/node", new { FlowJson = flowJson, NodeId = nodeId }, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<NodeExplanationViewModel>(response, cancellationToken, "step explanation").ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AssistGlossaryEntryViewModel>> SearchAssistGlossaryAsync(string? search, CancellationToken cancellationToken)
    {
        var url = string.IsNullOrWhiteSpace(search) ? "/api/assist/glossary" : "/api/assist/glossary?search=" + Uri.EscapeDataString(search.Trim());
        using var response = await httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<List<AssistGlossaryEntryViewModel>>(response, cancellationToken, "glossary").ConfigureAwait(false);
    }

    public async Task<ModulePromptViewModel> BuildModulePromptAsync(string flowJson, string moduleId, string? description, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/assist/module-prompt", new { FlowJson = flowJson, ModuleId = moduleId, Description = description }, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ModulePromptViewModel>(response, cancellationToken, "module prompt").ConfigureAwait(false);
    }

    public async Task<XmlSchemaTreeViewModel> AnalyzeXmlMappingSchemasAsync(XmlSchemaAnalysisRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/xml-mapping/schemas", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<XmlSchemaTreeViewModel>(response, cancellationToken, "XML schema tree").ConfigureAwait(false);
    }

    public async Task<MappingRuntimePreviewResponseViewModel> PreviewMappingRuntimeAsync(MappingRuntimePreviewRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<MappingRuntimePreviewResponseViewModel>(response, cancellationToken, "mapping runtime preview").ConfigureAwait(false);
    }

    public async Task<NativeMapConversionViewModel> ImportNativeXmlMappingAsync(XmlMappingImportRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/xml-mapping/import", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<NativeMapConversionViewModel>(response, cancellationToken, "native XML map proposal").ConfigureAwait(false);
    }

    public async Task<BizTalkSharedMapConversionViewModel> ImportSharedXmlMappingAsync(XmlMappingImportRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/xml-mapping/import-shared", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<BizTalkSharedMapConversionViewModel>(response, cancellationToken, "shared XML map proposal").ConfigureAwait(false);
    }

    public async Task<SharedXmlMappingConversionViewModel> ProposeSharedXmlMappingConversionAsync(XmlMappingSharedConversionRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/xml-mapping/shared-conversion", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<SharedXmlMappingConversionViewModel>(response, cancellationToken, "shared-engine XML mapping candidate").ConfigureAwait(false);
    }

    public async Task<BizTalkSolutionAnalysisViewModel> AnalyzeBizTalkSolutionAsync(AnalyzeBizTalkSolutionRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/biztalk-import/analyze", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<BizTalkSolutionAnalysisViewModel>(response, cancellationToken, "BizTalk migration analysis response").ConfigureAwait(false);
    }

    public async Task<XmlRulePreviewResultViewModel> PreviewXmlRulesAsync(XmlRulePreviewRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/biztalk-import/rules/preview", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<XmlRulePreviewResultViewModel>(response, cancellationToken, "XML rule preview").ConfigureAwait(false);
    }

    public async Task<FlowViewModel> ImportBizTalkDraftFlowAsync(CreateImportedBizTalkFlowRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/biztalk-import/flows", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowViewModel>(response, cancellationToken, "imported BizTalk flow response").ConfigureAwait(false);
    }

    public async Task<BizTalkUpdatePlanViewModel> PlanBizTalkFlowUpdateAsync(string flowId, CreateImportedBizTalkFlowRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"/api/biztalk-import/flows/{Uri.EscapeDataString(flowId)}/update-plan", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<BizTalkUpdatePlanViewModel>(response, cancellationToken, "BizTalk flow update plan").ConfigureAwait(false);
    }

    public async Task<BizTalkUpdateResultViewModel> UpdateBizTalkFlowAsync(string flowId, UpdateImportedBizTalkFlowRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"/api/biztalk-import/flows/{Uri.EscapeDataString(flowId)}/update", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<BizTalkUpdateResultViewModel>(response, cancellationToken, "BizTalk flow update result").ConfigureAwait(false);
    }

    public async Task<DownloadedFileViewModel> DownloadBizTalkScaffoldedModulesAsync(CreateImportedBizTalkFlowRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/biztalk-import/scaffolded-modules/download", request, cancellationToken).ConfigureAwait(false);
        return await ReadDownloadedFileAsync(response, cancellationToken, "scaffolded modules zip").ConfigureAwait(false);
    }

    public async Task<DownloadedFileViewModel> DownloadBizTalkControlFlowAsync(CreateImportedBizTalkFlowRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/biztalk-import/control-flow/download", request, cancellationToken).ConfigureAwait(false);
        return await ReadDownloadedFileAsync(response, cancellationToken, "ODX source control-flow model").ConfigureAwait(false);
    }

    public async Task<DownloadedFileViewModel> DownloadBizTalkScaffoldedModuleAsync(string moduleId, CreateImportedBizTalkFlowRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"/api/biztalk-import/scaffolded-modules/{Uri.EscapeDataString(moduleId)}/download", request, cancellationToken).ConfigureAwait(false);
        return await ReadDownloadedFileAsync(response, cancellationToken, "scaffolded module file").ConfigureAwait(false);
    }

    public async Task<FlowViewModel> CreateDesignedFlowAsync(CreateDesignedFlowRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/flow-designer/flows", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowViewModel>(response, cancellationToken, "created flow response").ConfigureAwait(false);
    }

    public async Task<FlowRunViewModel> RunFlowAsync(string flowId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"/api/flows/{Uri.EscapeDataString(flowId)}/run", content: null, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowRunViewModel>(response, cancellationToken, "flow run response").ConfigureAwait(false);
    }

    public async Task<FlowRunViewModel> ReleaseCollectedBatchAsync(string flowId, string instanceId, int expectedPayloadCount, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"/api/flows/{Uri.EscapeDataString(flowId)}/batches/{Uri.EscapeDataString(instanceId)}/release",
            new { ConfirmInstanceId = instanceId, ExpectedPayloadCount = expectedPayloadCount }, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowRunViewModel>(response, cancellationToken, "batch release response").ConfigureAwait(false);
    }

    public async Task<FlowRunViewModel> ReconcileNativeEffectAsync(string flowId, string instanceId, ReconcileNativeEffectRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"/api/flows/{Uri.EscapeDataString(flowId)}/native/{Uri.EscapeDataString(instanceId)}/reconcile", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowRunViewModel>(response, cancellationToken, "native recovery response").ConfigureAwait(false);
    }

    public async Task<FlowViewModel> SetFlowEnabledAsync(string flowId, bool enabled, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PatchAsJsonAsync($"/api/flows/{Uri.EscapeDataString(flowId)}/enabled", new SetFlowEnabledRequestViewModel(enabled), cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowViewModel>(response, cancellationToken, "updated flow response").ConfigureAwait(false);
    }

    public async Task<FlowViewModel> DuplicateFlowAsync(string flowId, string newFlowId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"/api/flows/{Uri.EscapeDataString(flowId)}/duplicate", new { Id = newFlowId }, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowViewModel>(response, cancellationToken, "duplicated flow response").ConfigureAwait(false);
    }

    public async Task<FlowViewModel> SetFlowCategoryAsync(string flowId, string? category, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PatchAsJsonAsync($"/api/flows/{Uri.EscapeDataString(flowId)}/category", new { Category = category }, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowViewModel>(response, cancellationToken, "updated flow response").ConfigureAwait(false);
    }

    public async Task DeleteFlowAsync(string flowId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.DeleteAsync($"/api/flows/{Uri.EscapeDataString(flowId)}", cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(problem?.Detail ?? problem?.Title ?? $"The API returned status code {(int)response.StatusCode}.");
        }
    }

    public Task<IReadOnlyList<ConfigValueViewModel>> GetConfigValuesAsync(CancellationToken cancellationToken)
        => GetListAsync<ConfigValueViewModel>("/api/config-values", cancellationToken);

    public Task<IReadOnlyList<string>> GetConfigReferencesAsync(CancellationToken cancellationToken)
        => GetListAsync<string>("/api/config-values/references", cancellationToken);

    public async Task<IReadOnlyList<string>> GetMappingEnvironmentNamesAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync("/api/config-values/mapping-environment-names", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<string[]>(response, cancellationToken, "mapping environment names").ConfigureAwait(false);
    }

    public async Task<RuntimeEncryptionViewModel> GetEncryptionAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync("/api/workspace/encryption", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<RuntimeEncryptionViewModel>(response, cancellationToken, "encryption status").ConfigureAwait(false);
    }

    public async Task<RuntimeEncryptionViewModel> SetEncryptionAsync(bool enabled, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PutAsJsonAsync("/api/workspace/encryption", new { Enabled = enabled }, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<RuntimeEncryptionViewModel>(response, cancellationToken, "encryption status").ConfigureAwait(false);
    }

    public async Task<RuntimeStorageViewModel> GetStorageAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync("/api/workspace/storage", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<RuntimeStorageViewModel>(response, cancellationToken, "storage settings").ConfigureAwait(false);
    }

    public async Task<StorageMigrationStatusViewModel> GetStorageMigrationAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync("/api/workspace/storage/migration", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<StorageMigrationStatusViewModel>(response, cancellationToken, "storage migration status").ConfigureAwait(false);
    }

    public async Task<StorageMigrationReportViewModel> RunStorageMigrationAsync(StorageMigrationRequestViewModel request, bool execute, CancellationToken cancellationToken)
    {
        using var migrationClient = clientFactory?.CreateClient("mulse-storage-migration");
        using var response = await (migrationClient ?? httpClient).PostAsJsonAsync(execute ? "/api/workspace/storage/migration/execute" : "/api/workspace/storage/migration/preview",
            request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<StorageMigrationReportViewModel>(response, cancellationToken, "storage migration verification").ConfigureAwait(false);
    }

    public async Task<ProcessingStatusViewModel> GetProcessingAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync("/api/workspace/processing", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ProcessingStatusViewModel>(response, cancellationToken, "processing status").ConfigureAwait(false);
    }

    public async Task<ProcessingBacklogViewModel> GetProcessingBacklogAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync("/api/workspace/processing/backlog", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ProcessingBacklogViewModel>(response, cancellationToken, "processing backlog").ConfigureAwait(false);
    }

    public async Task<ProcessingStatusViewModel> SetMaintenanceAsync(bool requested, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PutAsJsonAsync("/api/workspace/processing/maintenance", new { Requested = requested }, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ProcessingStatusViewModel>(response, cancellationToken, "processing status").ConfigureAwait(false);
    }

    public Task<IReadOnlyList<ConfigReferenceUsageViewModel>> GetConfigValueUsagesAsync(CancellationToken cancellationToken)
        => GetListAsync<ConfigReferenceUsageViewModel>("/api/config-values/usages", cancellationToken);

    public async Task<ConfigValueViewModel> SetConfigValueAsync(string reference, string value, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PutAsJsonAsync($"/api/config-values/{Uri.EscapeDataString(reference)}", new SetConfigValueRequestViewModel(value), cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ConfigValueViewModel>(response, cancellationToken, "config value response").ConfigureAwait(false);
    }

    public async Task<bool> TrySetConfigValueAsync(string reference, string expected, string value, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PutAsJsonAsync($"/api/config-values/{Uri.EscapeDataString(reference)}/if-unchanged", new { expected, value }, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    public async Task<Guid?> TrySetConfigValueAtRevisionAsync(string reference, Guid expectedRevision, string value, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PutAsJsonAsync($"/api/config-values/{Uri.EscapeDataString(reference)}/if-revision", new { expectedRevision, value }, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict) return null;
        var result = await ReadRequiredAsync<ConfigRevisionResponse>(response, cancellationToken, "config revision response").ConfigureAwait(false);
        if (result.Revision == Guid.Empty) throw new InvalidOperationException("The API returned an invalid configuration revision.");
        return result.Revision;
    }

    private sealed record ConfigRevisionResponse(Guid Revision);

    public async Task DeleteConfigValueAsync(string reference, CancellationToken cancellationToken)
    {
        using var response = await httpClient.DeleteAsync($"/api/config-values/{Uri.EscapeDataString(reference)}", cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(problem?.Detail ?? problem?.Title ?? $"The API returned status code {(int)response.StatusCode}.");
        }
    }

    public async Task<ModulePackageViewModel> ReloadModulePackageAsync(string packageId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"/api/module-packages/{Uri.EscapeDataString(packageId)}/reload", content: null, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ModulePackageViewModel>(response, cancellationToken, "module package response").ConfigureAwait(false);
    }

    public async Task<ModulePackageViewModel> SetModulePackageEnabledAsync(string packageId, bool enabled, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PatchAsJsonAsync($"/api/module-packages/{Uri.EscapeDataString(packageId)}/enabled", new { Enabled = enabled, Confirmation = enabled ? null : "UNLOAD PACKAGE" }, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ModulePackageViewModel>(response, cancellationToken, "module package response").ConfigureAwait(false);
    }

    public async Task<ModulePackageViewModel> RegisterModulePackageAsync(string id, string assemblyPath, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/module-packages", new { Id = id, AssemblyPath = assemblyPath, Enabled = true }, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ModulePackageViewModel>(response, cancellationToken, "module package response").ConfigureAwait(false);
    }

    public async Task<DownloadedFileViewModel> BackupWorkspaceAsync(string password, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/workspace/backup", new { Password = password }, cancellationToken).ConfigureAwait(false);
        return await ReadDownloadedFileAsync(response, cancellationToken, "workspace backup").ConfigureAwait(false);
    }

    public async Task<WorkspaceRestorePreviewViewModel> PreviewWorkspaceRestoreAsync(RestoreWorkspaceRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/workspace/restore/preview", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<WorkspaceRestorePreviewViewModel>(response, cancellationToken, "restore preview").ConfigureAwait(false);
    }

    public async Task<WorkspaceRestorePreviewViewModel> RestoreWorkspaceAsync(RestoreWorkspaceRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/workspace/restore", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<WorkspaceRestorePreviewViewModel>(response, cancellationToken, "restore result").ConfigureAwait(false);
    }

    public async Task<int> DeleteAllFlowsAsync(string confirmation, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/workspace/flows/delete-all", new { Confirmation = confirmation }, cancellationToken).ConfigureAwait(false);
        var result = await ReadRequiredAsync<DeletedFlowsResult>(response, cancellationToken, "deleted flow count").ConfigureAwait(false);
        return result.DeletedCount;
    }

    public async Task<AiAuthoringSettingsViewModel> GetAiAuthoringSettingsAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync("/api/authoring/settings", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<AiAuthoringSettingsViewModel>(response, cancellationToken, "AI authoring settings").ConfigureAwait(false);
    }

    public async Task<AiAuthoringSettingsViewModel> SetAiAuthoringSettingsAsync(UpdateAiAuthoringSettingsViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PutAsJsonAsync("/api/authoring/settings", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<AiAuthoringSettingsViewModel>(response, cancellationToken, "AI authoring settings").ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AiAuthoringModelViewModel>> GetCopilotModelsAsync(CancellationToken cancellationToken)
    {
        using var authoringClient = clientFactory?.CreateClient("mulse-ai-authoring");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/authoring/copilot/models");
        await AttachCopilotCredentialAsync(authoringClient ?? httpClient, request, cancellationToken, requireCopilot: true).ConfigureAwait(false);
        using var response = await (authoringClient ?? httpClient).SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<AiAuthoringModelViewModel[]>(response, cancellationToken, "Copilot model list").ConfigureAwait(false);
    }

    public async Task<AiAuthoringTestViewModel> TestAiAuthoringAsync(CancellationToken cancellationToken)
    {
        using var authoringClient = clientFactory?.CreateClient("mulse-ai-authoring");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/authoring/test");
        await AttachCopilotCredentialAsync(authoringClient ?? httpClient, request, cancellationToken).ConfigureAwait(false);
        using var response = await (authoringClient ?? httpClient).SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<AiAuthoringTestViewModel>(response, cancellationToken, "AI connection test").ConfigureAwait(false);
    }

    public async Task<AiAuthoringResponseViewModel> ChatAuthoringAsync(AiAuthoringRequestViewModel request, CancellationToken cancellationToken)
    {
        using var authoringClient = clientFactory?.CreateClient("mulse-ai-authoring");
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/authoring/chat") { Content = JsonContent.Create(request) };
        await AttachCopilotCredentialAsync(authoringClient ?? httpClient, message, cancellationToken).ConfigureAwait(false);
        using var response = await (authoringClient ?? httpClient).SendAsync(message, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<AiAuthoringResponseViewModel>(response, cancellationToken, "AI authoring response").ConfigureAwait(false);
    }

    public async Task<ConnectionAnalysisViewModel> AnalyzeConnectionAsync(ConnectionAssistanceRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/authoring/connection/analyze", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ConnectionAnalysisViewModel>(response, cancellationToken, "connection analysis").ConfigureAwait(false);
    }

    public async Task<ConnectionAssistanceResponseViewModel> AssistConnectionAsync(ConnectionAssistanceRequestViewModel request, CancellationToken cancellationToken)
    {
        using var authoringClient = clientFactory?.CreateClient("mulse-ai-authoring");
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/authoring/connection") { Content = JsonContent.Create(request) };
        await AttachCopilotCredentialAsync(authoringClient ?? httpClient, message, cancellationToken).ConfigureAwait(false);
        using var response = await (authoringClient ?? httpClient).SendAsync(message, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ConnectionAssistanceResponseViewModel>(response, cancellationToken, "connection assistance").ConfigureAwait(false);
    }

    public async Task<BizTalkAssistDisclosureViewModel> PreviewBizTalkAssistAsync(BizTalkAssistRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/authoring/biztalk-assist/preview", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<BizTalkAssistDisclosureViewModel>(response, cancellationToken, "BizTalk assist preview").ConfigureAwait(false);
    }

    public async Task<BizTalkAssistResponseViewModel> BizTalkAssistAsync(BizTalkAssistRequestViewModel request, CancellationToken cancellationToken)
    {
        using var authoringClient = clientFactory?.CreateClient("mulse-ai-authoring");
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/authoring/biztalk-assist") { Content = JsonContent.Create(request) };
        await AttachCopilotCredentialAsync(authoringClient ?? httpClient, message, cancellationToken).ConfigureAwait(false);
        using var response = await (authoringClient ?? httpClient).SendAsync(message, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<BizTalkAssistResponseViewModel>(response, cancellationToken, "BizTalk assist response").ConfigureAwait(false);
    }

    public async Task<CompareExplainDisclosureViewModel> PreviewCompareExplainAsync(CompareExplainRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/authoring/compare-explain/preview", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<CompareExplainDisclosureViewModel>(response, cancellationToken, "explanation preview").ConfigureAwait(false);
    }

    public async Task<CompareExplainResponseViewModel> CompareExplainAsync(CompareExplainRequestViewModel request, CancellationToken cancellationToken)
    {
        using var authoringClient = clientFactory?.CreateClient("mulse-ai-authoring");
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/authoring/compare-explain") { Content = JsonContent.Create(request) };
        await AttachCopilotCredentialAsync(authoringClient ?? httpClient, message, cancellationToken).ConfigureAwait(false);
        using var response = await (authoringClient ?? httpClient).SendAsync(message, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<CompareExplainResponseViewModel>(response, cancellationToken, "explanation").ConfigureAwait(false);
    }

    public async Task<OperationalDigestViewModel> GetOperationalDigestAsync(int hours, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"/api/assist/digest?hours={Math.Clamp(hours, 1, 168)}", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<OperationalDigestViewModel>(response, cancellationToken, "operational digest").ConfigureAwait(false);
    }

    public async Task<FlowReviewViewModel> GetFlowReviewAsync(string flowId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync("/api/assist/review/" + Uri.EscapeDataString(flowId), cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowReviewViewModel>(response, cancellationToken, "flow review").ConfigureAwait(false);
    }

    public async Task<FlowRunbookViewModel> BuildFlowRunbookAsync(string flowId, RunbookRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/assist/runbook/" + Uri.EscapeDataString(flowId), request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowRunbookViewModel>(response, cancellationToken, "flow runbook").ConfigureAwait(false);
    }

    public async Task<MapReviewViewModel> GetMapReviewAsync(string flowId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync("/api/assist/map-review/" + Uri.EscapeDataString(flowId), cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<MapReviewViewModel>(response, cancellationToken, "map review").ConfigureAwait(false);
    }

    public async Task<BlockerTriageViewModel> GetBlockerTriageAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync("/api/assist/triage", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<BlockerTriageViewModel>(response, cancellationToken, "blocker triage").ConfigureAwait(false);
    }

    public async Task<ConfigReviewViewModel> GetConfigReviewAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync("/api/assist/config-review", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<ConfigReviewViewModel>(response, cancellationToken, "config values review").ConfigureAwait(false);
    }

    public async Task<FailurePatternReportViewModel> GetFailurePatternsAsync(int take, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"/api/assist/explain/failures?take={Math.Clamp(take, 1, 200)}", cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FailurePatternReportViewModel>(response, cancellationToken, "failure patterns").ConfigureAwait(false);
    }

    public async Task<RunExplanationViewModel> ExplainRunAsync(string executionId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync("/api/assist/explain/run/" + Uri.EscapeDataString(executionId), cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<RunExplanationViewModel>(response, cancellationToken, "run explanation").ConfigureAwait(false);
    }

    public async Task<FlowWordingDisclosureViewModel> PreviewFlowWordingAsync(FlowWordingRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/authoring/flow-wording/preview", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowWordingDisclosureViewModel>(response, cancellationToken, "wording preview").ConfigureAwait(false);
    }

    public async Task<FlowWordingResponseViewModel> FlowWordingAsync(FlowWordingRequestViewModel request, CancellationToken cancellationToken)
    {
        using var authoringClient = clientFactory?.CreateClient("mulse-ai-authoring");
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/authoring/flow-wording") { Content = JsonContent.Create(request) };
        await AttachCopilotCredentialAsync(authoringClient ?? httpClient, message, cancellationToken).ConfigureAwait(false);
        using var response = await (authoringClient ?? httpClient).SendAsync(message, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowWordingResponseViewModel>(response, cancellationToken, "flow wording").ConfigureAwait(false);
    }

    public async Task<RunWordingDisclosureViewModel> PreviewRunWordingAsync(string executionId, RunWordingRequestViewModel request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/authoring/run-wording/" + Uri.EscapeDataString(executionId) + "/preview", request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<RunWordingDisclosureViewModel>(response, cancellationToken, "run wording preview").ConfigureAwait(false);
    }

    public async Task<FlowWordingResponseViewModel> RunWordingAsync(string executionId, RunWordingRequestViewModel request, CancellationToken cancellationToken)
    {
        using var authoringClient = clientFactory?.CreateClient("mulse-ai-authoring");
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/authoring/run-wording/" + Uri.EscapeDataString(executionId)) { Content = JsonContent.Create(request) };
        await AttachCopilotCredentialAsync(authoringClient ?? httpClient, message, cancellationToken).ConfigureAwait(false);
        using var response = await (authoringClient ?? httpClient).SendAsync(message, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<FlowWordingResponseViewModel>(response, cancellationToken, "run wording").ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AiActivityEntryViewModel>> GetAiActivityAsync(string? flowId, int take, CancellationToken cancellationToken)
    {
        var url = "/api/assist/activity?take=" + take + (string.IsNullOrWhiteSpace(flowId) ? "" : "&flowId=" + Uri.EscapeDataString(flowId.Trim()));
        using var response = await httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<List<AiActivityEntryViewModel>>(response, cancellationToken, "AI activity").ConfigureAwait(false);
    }

    private async Task AttachCopilotCredentialAsync(HttpClient destinationClient, HttpRequestMessage request, CancellationToken cancellationToken, bool requireCopilot = false)
    {
        if (copilotCredential is null)
        {
            if (requireCopilot) throw new InvalidOperationException("Connect your GitHub account under Configuration > My GitHub connection before loading Copilot models.");
            return;
        }
        if (!requireCopilot)
        {
            var settings = await GetAiAuthoringSettingsAsync(cancellationToken).ConfigureAwait(false);
            if (settings.Provider != "GitHubCopilot") return;
        }
        var token = await copilotCredential.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        if (token is null) throw new InvalidOperationException("Connect your GitHub account under Configuration > AI assistance before using Copilot.");
        if (!CopilotUserCredential.IsValid(token)) throw new InvalidOperationException("Your GitHub credential is invalid. Reconnect your account.");
        var destination = new Uri(destinationClient.BaseAddress ?? throw new InvalidOperationException("The Mulse API base URL is missing."), request.RequestUri!);
        if (destination.Scheme != Uri.UriSchemeHttps && !(destination.Scheme == Uri.UriSchemeHttp && destination.IsLoopback))
            throw new InvalidOperationException("Per-user GitHub credentials require an HTTPS Mulse API URL (HTTP is allowed only on loopback).");
        request.Headers.Add(CopilotUserCredential.HeaderName, token);
    }

    private sealed record DeletedFlowsResult(int DeletedCount);

    private async Task<IReadOnlyList<TModel>> GetListAsync<TModel>(string url, CancellationToken cancellationToken)
    {
        return await httpClient.GetFromJsonAsync<TModel[]>(url, cancellationToken).ConfigureAwait(false)
            ?? [];
    }

    private static async Task<TModel> ReadRequiredAsync<TModel>(HttpResponseMessage response, CancellationToken cancellationToken, string responseName)
    {
        if (response.IsSuccessStatusCode)
        {
            return await response.Content.ReadFromJsonAsync<TModel>(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The API returned an empty {responseName}.");
        }

        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken).ConfigureAwait(false);
        var detail = problem?.Detail ?? problem?.Title ?? $"The API returned status code {(int)response.StatusCode}.";
        throw new InvalidOperationException(detail);
    }

    private static async Task<DownloadedFileViewModel> ReadDownloadedFileAsync(HttpResponseMessage response, CancellationToken cancellationToken, string responseName)
    {
        if (!response.IsSuccessStatusCode)
        {
            // The download endpoints return a plain-text 404 body (rather than JSON) when no scaffolded module
            // matches, so fall back to reading it as text instead of attempting JSON deserialization.
            var errorText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(errorText)
                ? $"The API returned status code {(int)response.StatusCode} while downloading the {responseName}."
                : errorText);
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
            ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
            ?? $"{responseName.Replace(' ', '-')}.dat";
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        return new DownloadedFileViewModel(fileName, contentType, bytes);
    }
}
