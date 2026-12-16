namespace Mulse.Ui.Models;

/// <summary>Session-only visual input that has not been applied to its map.</summary>
public sealed class PendingMappingInputs
{
    public sealed record Entry(object Key, string Description, string Text);

    private readonly Dictionary<object, Entry> _entries = new(ReferenceEqualityComparer.Instance);
    public event Action? Changed;
    public long Revision { get; private set; }
    public bool HasEntries => _entries.Count != 0;
    public IReadOnlyCollection<Entry> Entries => _entries.Values;

    public string? Get(object key) => _entries.TryGetValue(key, out var entry) ? entry.Text : null;

    public void Set(object key, string description, string text)
    {
        if (_entries.TryGetValue(key, out var current) && current.Description == description && current.Text == text) return;
        _entries[key] = new(key, description, text);
        Notify();
    }

    public void Remove(object key)
    {
        if (_entries.Remove(key)) Notify();
    }

    public void Clear()
    {
        if (_entries.Count == 0) return;
        _entries.Clear();
        Notify();
    }

    private void Notify()
    {
        Revision++;
        Changed?.Invoke();
    }
}
