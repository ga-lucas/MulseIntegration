using Mulse.Modules;
using Service.Models;

namespace Service.Flows;

public static class ConditionPreview
{
    public static ConditionPreviewResponse Evaluate(ConditionPreviewRequest request, CancellationToken cancellationToken)
    {
        if (request.Groups is null || request.Groups.Count is < 1 or > 64 || request.Samples is null || request.Samples.Count is < 1 or > 32)
            throw new ArgumentException("Supply 1 to 64 condition groups and 1 to 32 synthetic messages.");
        var conditions = request.Groups.Select(group =>
        {
            if (group is null || string.IsNullOrWhiteSpace(group.Name) || group.Name.Length > 256 || group.ConditionJson is null)
                throw new ArgumentException("Each condition group requires a name and conditions JSON.");
            if (group.ConditionJson.Length > 65536) throw new ArgumentException("Conditions exceed 65536 characters per group.");
            var parsed = DecisionRuntime.ParseConditions(string.IsNullOrWhiteSpace(group.ConditionJson) ? "[]" : group.ConditionJson, group.Name);
            if (parsed.Count > 32) throw new ArgumentException("Preview supports at most 32 conditions per group.");
            return parsed;
        }).ToArray();
        DeliveryRouting.Validate(request.Routing, conditions);
        var results = new List<ConditionMatch>();
        var totalSize = 0;
        foreach (var sample in request.Samples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sample is null || string.IsNullOrWhiteSpace(sample.Name) || sample.Name.Length > 256 || sample.Content is null
                || sample.ContentType is null || sample.ContentType.Length > 256 || sample.Metadata is null || sample.Metadata.Count > 128
                || sample.Metadata.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null))
                throw new ArgumentException("Each synthetic message needs a name, content, contentType and non-null metadata values (at most 128 keys).");
            totalSize += sample.Content.Length + sample.Metadata.Sum(pair => pair.Key.Length + pair.Value.Length);
            if (totalSize > 262144) throw new ArgumentException("Synthetic messages exceed 262144 characters.");
            var payload = new IntegrationPayload(sample.Name, BinaryData.FromString(sample.Content), sample.ContentType,
                new Dictionary<string, string>(sample.Metadata, StringComparer.OrdinalIgnoreCase));
            var matches = DeliveryRouting.Select(payload, conditions, request.Routing, "condition preview", cancellationToken);
            results.Add(new(sample.Name, matches, matches.Count == 0 && request.Routing?.Unmatched == "Fail", matches.Count == 0 && request.Routing?.Unmatched == "Quarantine"));
        }
        return new(results);
    }
}
