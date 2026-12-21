namespace Service.ConfigValues;

public sealed class MappingEnvironmentPolicy
{
    private static readonly StringComparer NameComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly HashSet<string> _allowed;
    private readonly Func<string, string?> _read;

    public MappingEnvironmentPolicy(IEnumerable<string> names) : this(names, name => Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Process)) { }

    internal MappingEnvironmentPolicy(IEnumerable<string> names, Func<string, string?> read)
    {
        var entries = names.ToArray();
        if (entries.Length > 128 || entries.Any(name => !ValidName(name)))
            throw new ArgumentException("Mapping environment allowlist must contain at most 128 valid environment variable names.", nameof(names));
        _allowed = new(entries, NameComparer);
        Names = Array.AsReadOnly(_allowed.Order(NameComparer).ToArray());
        _read = read;
    }

    public IReadOnlyList<string> Names { get; }

    public string Resolve(string name)
    {
        if (!_allowed.TryGetValue(name, out var configured))
            throw new InvalidOperationException($"Environment variable '{name}' is not allowed for mapping by the host.");
        return _read(configured) ?? throw new InvalidOperationException($"Allowed environment variable '{configured}' is not set in the service process.");
    }

    private static bool ValidName(string? name)
        => name is { Length: > 0 and <= 128 } && (char.IsAsciiLetter(name[0]) || name[0] == '_')
            && name.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
}
