using System.Text.Json.Serialization;
using Mulse.Modules.Mapping;

namespace Mulse.Ui.Models;

public sealed class ParsedDataMapViewModel
{
    public int Version { get; set; } = 1;
    public string RecordPath { get; set; } = string.Empty;
    public List<string> InputFields { get; set; } = [];
    public List<string> OutputFields { get; set; } = [];
    public List<ParsedDataFieldViewModel> Fields { get; set; } = [];
    public List<ParsedDataFormulaFunctionViewModel> CustomFunctions { get; set; } = [];
}

public sealed class ParsedDataFieldViewModel
{
    public string SourcePath { get; set; } = string.Empty;
    public string TargetPath { get; set; } = string.Empty;
    public string Kind { get; set; } = "Field";
    public string ConstantJson { get; set; } = "null";
    public string Missing { get; set; } = "Error";
    public string DefaultJson { get; set; } = "null";
    public bool FirstOccurrence { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FirstElementStringValue { get; set; }
    public string TransformModule { get; set; } = string.Empty;
    public Dictionary<string, string> TransformSettings { get; set; } = [];
    public List<ParsedDataTransformInputViewModel> TransformInputs { get; set; } = [];
    public ParsedDataFormulaExpression? Formula { get; set; }
    public ParsedDataFormulaExpression? FormulaCondition { get; set; }
    public ParsedDataFormulaExpression? ItemCondition { get; set; }
    [JsonIgnore]
    public string FormulaText { get; set; } = string.Empty;
    [JsonIgnore]
    public string FormulaConditionText { get; set; } = string.Empty;
    [JsonIgnore]
    public string ItemConditionText { get; set; } = string.Empty;
    public string SourceScope { get; set; } = "Current";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool EmitObjectOnNull { get; set; }
    public List<ParsedDataFieldViewModel> Fields { get; set; } = [];
    public List<string> InputFields { get; set; } = [];
    public List<string> OutputFields { get; set; } = [];
    public List<ParsedDataConditionViewModel> Conditions { get; set; } = [];
    public string ConditionMatch { get; set; } = "All";
    public string Otherwise { get; set; } = "Omit";
    public string OtherwiseJson { get; set; } = "null";
    public List<ParsedDataTransformStepViewModel> TransformChain { get; set; } = [];
}

public sealed class ParsedDataFormulaFunctionViewModel
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<ParsedDataFormulaParameter> Parameters { get; set; } = [];
    public ParsedDataFormulaExpression? Body { get; set; }
    public string? OriginalSource { get; set; }
    public string? OriginalSourceLanguage { get; set; }
    public List<string> Usages { get; set; } = [];
    [JsonIgnore]
    public string BodyText { get; set; } = string.Empty;
    [JsonIgnore]
    public string ParameterNamesText { get; set; } = string.Empty;
}

public sealed class ParsedDataTransformInputViewModel
{
    public string Kind { get; set; } = "Field";
    public string SourcePath { get; set; } = string.Empty;
    public string ConstantJson { get; set; } = "null";
    public string SourceScope { get; set; } = "Current";
}

public sealed class ParsedDataTransformStepViewModel
{
    public string Module { get; set; } = string.Empty;
    public Dictionary<string, string> Settings { get; set; } = [];
    public List<ParsedDataTransformInputViewModel> Inputs { get; set; } = [new() { Kind = "Previous" }];
}

public sealed class ParsedDataConditionViewModel
{
    public string SourcePath { get; set; } = string.Empty;
    public string SourceScope { get; set; } = "Current";
    public string Operator { get; set; } = "Exists";
    public string ValueJson { get; set; } = "null";
}

public sealed record ParsedMappingSourceViewModel(string Id, string Module, Dictionary<string, string> Settings, string OwnerId = "");
public sealed record ParsedDataUpstreamStepViewModel(string Module, Dictionary<string, string> Settings, string Id = "");
public sealed record ParsedDataUpstreamRequestViewModel(string SourceId, string TargetSourceId, IReadOnlyList<ParsedDataUpstreamStepViewModel> Steps, bool TargetHasCondition = false);
public sealed record ParsedDataSampleRequestViewModel(string Text, string Format = "Auto", string RecordPath = "", string? ParserModule = null,
    Dictionary<string, string>? ParserSettings = null, string? BinaryContent = null, string? FileName = null, string? ContentType = null, bool AllowTrustedPlugins = false,
    ParsedDataUpstreamRequestViewModel? Upstream = null);
public sealed record ParsedDataInspectionViewModel(string ParsedData, IReadOnlyList<string> Fields, int RecordCount, IReadOnlyList<string>? Samples = null);
public sealed record ParsedDataPreviewRequestViewModel(string MappingJson, string ParsedData, string Format = "Auto", string? ExpectedJson = null, bool AllowTrustedPlugins = false);
public sealed record ParsedDataPreviewViewModel(string OutputJson, bool? MatchesExpected = null);
