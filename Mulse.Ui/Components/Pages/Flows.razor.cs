using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Mulse.Ui.Models;

namespace Mulse.Ui.Components.Pages;

public partial class Flows
{
    private ElementReference _actionEditor;
    private bool _focusAction;
    private string _search = string.Empty;
    private string _categoryFilter = string.Empty;
    private string _statusFilter = string.Empty;
    private string _triggerFilter = string.Empty;
    private string _moduleFilter = string.Empty;
    private bool _unresolvedOnly;
    private bool _descending;
    private const string FilterStorageKey = "mulse.flow-list.filters.v1";
    private readonly SemaphoreSlim _filterStorageLock = new(1, 1);
    private long _filterStorageRevision;
    private bool _filterStorageReady;
    private string? _filterStorageError;
    private sealed record StoredFilters(string? Search, string? Category, string? Status, string? Trigger, string? Module, bool UnresolvedOnly, bool Descending);
    private FlowViewModel? _managedFlow;
    private string _flowAction = string.Empty;
    private string _newFlowId = string.Empty;
    private string _newCategory = string.Empty;

    private bool IsBusy => _isManagingFlow || _isRunningFlow || _isTogglingFlowEnabled || _reviewLoading;
    private string ActionTitle => _flowAction switch
    {
        "duplicate" => "Duplicate flow",
        "category" => "Save category",
        _ => "Delete flow"
    };

    private IEnumerable<string> Categories => _flows.Select(flow => flow.Category)
        .OfType<string>().Where(category => !string.IsNullOrWhiteSpace(category))
        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<FlowViewModel> FilteredFlows => new FlowListFilter(
        _search, _statusFilter, _triggerFilter, _moduleFilter,
        _categoryFilter.StartsWith("category:", StringComparison.Ordinal) ? _categoryFilter[9..] : null,
        _categoryFilter == "none", _unresolvedOnly, _descending).Apply(_flows, _configUsages);

    private async Task RestoreFiltersAsync()
    {
        try
        {
            var json = await JS.InvokeAsync<string?>("localStorage.getItem", FilterStorageKey);
            if (!string.IsNullOrEmpty(json))
            {
                var saved = JsonSerializer.Deserialize<StoredFilters>(json) ?? throw new JsonException("Expected filter settings.");
                if (saved.Category is not null && saved.Category != "" && saved.Category != "none" && !saved.Category.StartsWith("category:", StringComparison.Ordinal)
                    || saved.Status is not null && saved.Status is not ("" or "enabled" or "disabled"))
                    throw new JsonException("Invalid filter settings.");
                _search = saved.Search ?? string.Empty;
                _categoryFilter = saved.Category ?? string.Empty;
                _statusFilter = saved.Status ?? string.Empty;
                _triggerFilter = saved.Trigger ?? string.Empty;
                _moduleFilter = saved.Module ?? string.Empty;
                _unresolvedOnly = saved.UnresolvedOnly;
                _descending = saved.Descending;
            }
        }
        catch (Exception exception) when (exception is JSException or JSDisconnectedException or JsonException)
        {
            _filterStorageError = "Unable to restore saved flow filters. Current filters still work; change or clear them to replace the saved selection.";
        }
        finally { _filterStorageReady = true; }
    }

    private Task SaveFiltersAsync() => WriteFiltersAsync(JsonSerializer.Serialize(new StoredFilters(
        _search, _categoryFilter, _statusFilter, _triggerFilter, _moduleFilter, _unresolvedOnly, _descending)));

    private Task ClearFiltersAsync()
    {
        _search = _categoryFilter = _statusFilter = _triggerFilter = _moduleFilter = string.Empty;
        _unresolvedOnly = _descending = false;
        return WriteFiltersAsync(null);
    }

    private async Task WriteFiltersAsync(string? json)
    {
        var revision = ++_filterStorageRevision;
        await _filterStorageLock.WaitAsync();
        try
        {
            if (revision != _filterStorageRevision) return;
            if (json is null) await JS.InvokeVoidAsync("localStorage.removeItem", FilterStorageKey);
            else await JS.InvokeVoidAsync("localStorage.setItem", FilterStorageKey, json);
            if (revision == _filterStorageRevision) _filterStorageError = null;
        }
        catch (Exception exception) when (exception is JSException or JSDisconnectedException)
        {
            if (revision == _filterStorageRevision) _filterStorageError = "Unable to save flow filters in this browser. The current selection still applies until you leave this page.";
        }
        finally { _filterStorageLock.Release(); }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            await RestoreFiltersAsync();
            StateHasChanged();
        }
        if (_focusAction)
        {
            _focusAction = false;
            await _actionEditor.FocusAsync();
        }
    }

    private void BeginAction(FlowViewModel flow, string action)
    {
        _managedFlow = flow;
        _focusAction = true;
        _flowAction = action;
        _newCategory = flow.Category ?? string.Empty;
        _newFlowId = $"{flow.Id}-copy";
        var suffix = 2;
        while (_flows.Any(candidate => string.Equals(candidate.Id, _newFlowId, StringComparison.OrdinalIgnoreCase)))
        {
            _newFlowId = $"{flow.Id}-copy-{suffix++}";
        }
        _errorMessage = _lastRunMessage = null;
    }

    private void CancelAction() => _managedFlow = null;

    private async Task SaveActionAsync()
    {
        if (_managedFlow is not { } flow || IsBusy)
        {
            return;
        }

        _isManagingFlow = true;
        _errorMessage = _lastRunMessage = null;
        try
        {
            switch (_flowAction)
            {
                case "duplicate":
                    if (string.IsNullOrWhiteSpace(_newFlowId))
                    {
                        throw new ArgumentException("A new flow ID is required.");
                    }
                    var copy = await ApiClient.DuplicateFlowAsync(flow.Id, _newFlowId.Trim(), CancellationToken.None);
                    _lastRunMessage = $"Created disabled flow '{copy.Id}' from '{flow.Id}'. Clear filters if the copy is not visible.";
                    break;
                case "category":
                    var updated = await ApiClient.SetFlowCategoryAsync(flow.Id, _newCategory, CancellationToken.None);
                    _lastRunMessage = $"Flow '{updated.Id}' category is now '{updated.Category ?? "Uncategorized"}'.";
                    break;
                case "delete":
                    await ApiClient.DeleteFlowAsync(flow.Id, CancellationToken.None);
                    _lastRunMessage = $"Deleted flow '{flow.Id}'.";
                    break;
                default:
                    throw new InvalidOperationException("Unknown flow action.");
            }
            _managedFlow = null;
            await LoadAsync();
        }
        catch (Exception exception)
        {
            _errorMessage = $"Unable to {_flowAction} flow '{flow.Id}': {exception.Message}";
        }
        finally
        {
            _isManagingFlow = false;
        }
    }
}
