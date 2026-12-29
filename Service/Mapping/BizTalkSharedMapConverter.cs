namespace Service.Mapping;

public sealed record BizTalkSharedMapConversion(
    SharedXmlMappingConversion Shared,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> PendingFunctions);

public static class BizTalkSharedMapConverter
{
    public static BizTalkSharedMapConversion Convert(string mapXml, IReadOnlyList<string> sourceSchemas,
        IReadOnlyList<string> targetSchemas, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (BizTalkDirectScalarMapConverter.TryConvert(mapXml, sourceSchemas, targetSchemas, cancellationToken, out var direct))
            return direct!;
        var (native, sourceDocuments) = BizTalkNativeMapConverter.ConvertWithSourceDocuments(
            mapXml, sourceSchemas, targetSchemas, cancellationToken, embedSchemas: false);
        if (native.UnconvertedRecordTargets.Count > 0)
            throw new ArgumentException($"Scripting functoids build target records that cannot be converted. Rebuild them in a manual shared map and supply an explicit choice; no partial choice was produced. Target records: {string.Join(", ", native.UnconvertedRecordTargets)}.");
        var shared = XmlMappingSharedConverter.Convert(native.MappingJson, sourceDocuments, targetSchemas, cancellationToken, allowStubs: true);
        return new(shared, native.Warnings, native.PendingFunctions);
    }
}
