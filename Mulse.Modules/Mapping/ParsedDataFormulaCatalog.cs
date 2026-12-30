namespace Mulse.Modules.Mapping;

/// <summary>Shared limits and identifiers for mapping formula functions.</summary>
public static class ParsedDataFormulaCatalog
{
    public const int MaxDepth = 16;
    public const int MaxNodes = 128;
    public const int MaxConstantLength = 4096;
    public const int MaxCustomFunctions = 64;
    public const int MaxCustomParameters = 16;
    public const int MaxOriginalSourceLength = 16384;
    public const int MaxDescriptionLength = 4096;
    public const int MaxUsages = 64;
    public const int MaxUsageLength = 1024;

    public static bool IsIdentifier(string? name)
        => !string.IsNullOrEmpty(name) && name.Length <= 64 && (char.IsAsciiLetter(name[0]) || name[0] == '_')
            && name.All(static character => char.IsAsciiLetterOrDigit(character) || character == '_');
}
