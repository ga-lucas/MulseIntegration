using System.Reflection;
using Microsoft.JSInterop;
using Mulse.Ui.Components.Pages;
using Mulse.Ui.Models;

namespace Service.Tests;

public sealed class FlowFilterStorageUiTests
{
    [Fact]
    public async Task FiltersAndSort_RestoreAcrossPageInstancesAndClearStoredSelection()
    {
        var browser = new BrowserStorage();
        var first = Page(browser);
        Set(first, "_search", "sql");
        Set(first, "_categoryFilter", "category:Sales");
        Set(first, "_statusFilter", "enabled");
        Set(first, "_triggerFilter", "Interval");
        Set(first, "_moduleFilter", "sql-fetch");
        Set(first, "_unresolvedOnly", true);
        Set(first, "_descending", true);
        await Call(first, "SaveFiltersAsync");

        var second = Page(browser);
        await Call(second, "RestoreFiltersAsync");
        Assert.Equal("sql", Get(second, "_search"));
        Assert.Equal("category:Sales", Get(second, "_categoryFilter"));
        Assert.Equal("enabled", Get(second, "_statusFilter"));
        Assert.Equal("Interval", Get(second, "_triggerFilter"));
        Assert.Equal("sql-fetch", Get(second, "_moduleFilter"));
        Assert.Equal(true, Get(second, "_unresolvedOnly"));
        Assert.Equal(true, Get(second, "_descending"));
        Set(second, "_flows", new FlowViewModel[]
        {
            new("Orders", true, "Interval", null, false, ["input"], ["parsed"], ["sql-fetch"], ["json-parse"], [], ["json-render"], ["http-deliver"], [], [], [], [], Category: "Sales"),
            new("Invoice", true, "Interval", null, false, ["input"], ["parsed"], ["sql-fetch"], ["json-parse"], [], ["json-render"], ["http-deliver"], [], [], [], [], Category: "Finance")
        });
        Set(second, "_configUsages", new ConfigReferenceUsageViewModel[] { new("path", "Orders", "fetch", false) });
        var filtered = (IReadOnlyList<FlowViewModel>)second.GetType().GetProperty("FilteredFlows", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(second)!;
        Assert.Equal("Orders", Assert.Single(filtered).Id);

        await Call(second, "ClearFiltersAsync");
        Assert.Null(browser.Value);
        var third = Page(browser);
        await Call(third, "RestoreFiltersAsync");
        Assert.Equal(string.Empty, Get(third, "_categoryFilter"));
        Assert.Equal(string.Empty, Get(third, "_search"));
        Assert.Equal(false, Get(third, "_descending"));
        Assert.Equal(false, Get(third, "_unresolvedOnly"));
    }

    [Fact]
    public async Task ClearWaitsForEarlierSaveAndWins()
    {
        var browser = new BrowserStorage { DelayWrite = true };
        var page = Page(browser);
        Set(page, "_categoryFilter", "category:Sales");
        var saving = Call(page, "SaveFiltersAsync");
        await browser.WriteStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        var clearing = Call(page, "ClearFiltersAsync");
        browser.ContinueWrite.SetResult();
        await Task.WhenAll(saving, clearing).WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(browser.Value);
    }

    [Fact]
    public async Task InvalidOrUnavailableStorage_ReportsProblemWithoutBlockingFilters()
    {
        var browser = new BrowserStorage { Value = "{invalid" };
        var page = Page(browser);
        await Call(page, "RestoreFiltersAsync");
        Assert.Equal(true, Get(page, "_filterStorageReady"));
        Assert.Contains("Unable to restore", (string)Get(page, "_filterStorageError")!);
        browser.Fail = true;
        Set(page, "_categoryFilter", "none");
        await Call(page, "SaveFiltersAsync");
        Assert.Equal("none", Get(page, "_categoryFilter"));
        Assert.Contains("Unable to save", (string)Get(page, "_filterStorageError")!);
    }

    private static Flows Page(BrowserStorage browser)
    {
        var page = new Flows();
        page.GetType().GetProperty("JS", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, browser);
        return page;
    }
    private static object? Get(Flows page, string name) => page.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page);
    private static void Set(Flows page, string name, object value) => page.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);
    private static Task Call(Flows page, string name) => (Task)page.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;

    private sealed class BrowserStorage : IJSRuntime
    {
        public string? Value { get; set; }
        public bool Fail { get; set; }
        public bool DelayWrite { get; set; }
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, CancellationToken.None, args);
        public async ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (Fail) throw new JSException("Storage unavailable");
            if (identifier == "localStorage.getItem") return (T)(object?)Value!;
            if (identifier == "localStorage.setItem")
            {
                if (DelayWrite)
                {
                    WriteStarted.TrySetResult();
                    await ContinueWrite.Task.WaitAsync(cancellationToken);
                }
                Value = (string)args![1]!;
            }
            else if (identifier == "localStorage.removeItem") Value = null;
            else throw new InvalidOperationException(identifier);
            return default!;
        }
    }
}
