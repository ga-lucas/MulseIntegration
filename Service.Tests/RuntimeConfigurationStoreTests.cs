using Microsoft.Extensions.Options;
using Mulse.Modules.Security;

namespace Service.Tests;

/// <summary>
/// Exercises <see cref="RuntimeConfigurationStore"/> against a real (temp-directory) JSON file, since it's a
/// thin persistence layer whose correctness is mostly about actually reading/writing/round-tripping state -
/// a pure in-memory fake would defeat the point of testing it.
/// </summary>
public sealed class RuntimeConfigurationStoreTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(Path.GetTempPath(), "mulse-tests-" + Guid.NewGuid());

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private RuntimeConfigurationStore CreateStore(MulseOptions? options = null, IRuntimeStatePayloadProtector? protector = null)
    {
        options ??= new MulseOptions();
        options = new MulseOptions
        {
            RuntimeStatePath = Path.Combine(_tempDirectory, "mulse-runtime.json"),
            PluginDirectories = options.PluginDirectories,
            Pipelines = options.Pipelines
        };
        return new RuntimeConfigurationStore(Options.Create(options), new FakeHostEnvironment(), protector ?? NoOpRuntimeStatePayloadProtector.Instance);
    }

    [Theory]
    [InlineData("add-flow", false)]
    [InlineData("update-flow", false)]
    [InlineData("delete-flow", false)]
    [InlineData("add-retry", false)]
    [InlineData("update-retry", false)]
    [InlineData("delete-stage", false)]
    [InlineData("delete-execution", false)]
    [InlineData("add-flow", true)]
    [InlineData("update-flow", true)]
    [InlineData("delete-flow", true)]
    [InlineData("add-retry", true)]
    [InlineData("update-retry", true)]
    [InlineData("delete-stage", true)]
    [InlineData("delete-execution", true)]
    public async Task FailedMutation_DoesNotPublishOrPersistChanges(string operation, bool cancel)
    {
        var protector = new FailingProtector();
        var store = CreateStore(protector: protector);
        await store.UpsertFlowAsync(new() { Id = "flow-a", Name = "Original" }, TestContext.Current.CancellationToken);
        await store.UpsertRetryStateAsync(new() { FlowId = "flow-a", ExecutionId = "e1", StageId = "augment:0", AttemptsMade = 1 }, TestContext.Current.CancellationToken);
        await store.UpsertRetryStateAsync(new() { FlowId = "flow-a", ExecutionId = "e1", StageId = "augment:1", AttemptsMade = 1 }, TestContext.Current.CancellationToken);
        var original = System.Text.Json.JsonSerializer.Serialize(store.GetState());
        var path = Path.Combine(_tempDirectory, "mulse-runtime.json");
        var originalBytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        protector.OnProtect = () =>
        {
            Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(store.GetState()));
            if (cancel) cancellation.Cancel();
            else throw new IOException("Injected persistence failure.");
        };
        Task Mutate() => operation switch
        {
            "add-flow" => store.UpsertFlowAsync(new() { Id = "flow-b" }, cancellation.Token),
            "update-flow" => store.UpsertFlowAsync(new() { Id = "flow-a", Name = "Changed" }, cancellation.Token),
            "delete-flow" => store.DeleteFlowAsync("flow-a", cancellation.Token),
            "add-retry" => store.UpsertRetryStateAsync(new() { FlowId = "flow-a", ExecutionId = "e2", StageId = "augment:0" }, cancellation.Token),
            "update-retry" => store.UpsertRetryStateAsync(new() { FlowId = "flow-a", ExecutionId = "e1", StageId = "augment:0", AttemptsMade = 2 }, cancellation.Token),
            "delete-stage" => store.DeleteRetryStateAsync("flow-a", "e1", "augment:0", cancellation.Token),
            "delete-execution" => store.DeleteAllRetryStateForExecutionAsync("flow-a", "e1", cancellation.Token),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(Mutate);
        else await Assert.ThrowsAsync<IOException>(Mutate);
        Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(store.GetState()));
        Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(CreateStore().GetState()));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(_tempDirectory, "*.tmp"));

        protector.OnProtect = null;
        await store.SetConfigValueAsync("after-failure", "saved", TestContext.Current.CancellationToken);
        var reloaded = CreateStore().GetState();
        Assert.Equal("saved", reloaded.ConfigValues["after-failure"]);
        reloaded.ConfigValues.Clear();
        reloaded.ConfigRevisions.Clear();
        Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(reloaded));
    }

    private sealed class FailingProtector : IRuntimeStatePayloadProtector
    {
        public Action? OnProtect { get; set; }
        public byte[] Protect(byte[] plaintext) { OnProtect?.Invoke(); return plaintext; }
        public byte[] Unprotect(byte[] protectedPayload) => protectedPayload;
    }

    [Fact]
    public void Constructor_NoExistingFile_SeedsStateFromOptionsAndWritesFile()
    {
        var seedPipeline = new PipelineDefinition { Id = "seed-flow" };
        var store = CreateStore(new MulseOptions { Pipelines = [seedPipeline] });

        var state = store.GetState();

        Assert.Single(state.Pipelines);
        Assert.Equal("seed-flow", state.Pipelines[0].Id);
        Assert.True(File.Exists(Path.Combine(_tempDirectory, "mulse-runtime.json")));
    }

    [Fact]
    public async Task UpsertFlowAsync_NewFlow_AddsAndPersistsAcrossNewStoreInstance()
    {
        var options = new MulseOptions { RuntimeStatePath = Path.Combine(_tempDirectory, "mulse-runtime.json") };
        var store = new RuntimeConfigurationStore(Options.Create(options), new FakeHostEnvironment(), NoOpRuntimeStatePayloadProtector.Instance);

        await store.UpsertFlowAsync(new PipelineDefinition { Id = "flow-a" }, CancellationToken.None);

        var reloaded = new RuntimeConfigurationStore(Options.Create(options), new FakeHostEnvironment(), NoOpRuntimeStatePayloadProtector.Instance);
        Assert.Contains(reloaded.GetState().Pipelines, pipeline => pipeline.Id == "flow-a");
    }

    [Fact]
    public async Task UpsertFlowAsync_ExistingFlow_ReplacesRatherThanDuplicates()
    {
        var store = CreateStore();
        await store.UpsertFlowAsync(new PipelineDefinition { Id = "flow-a", Enabled = true }, CancellationToken.None);
        await store.UpsertFlowAsync(new PipelineDefinition { Id = "flow-a", Enabled = false }, CancellationToken.None);

        var state = store.GetState();
        var match = Assert.Single(state.Pipelines, pipeline => pipeline.Id == "flow-a");
        Assert.False(match.Enabled);
    }

    [Fact]
    public async Task DeleteFlowAsync_RemovesFlowAndItsOrchestrationAndRetryState()
    {
        var store = CreateStore();
        await store.UpsertFlowAsync(new PipelineDefinition { Id = "flow-a" }, CancellationToken.None);
        await store.UpsertOrchestrationCheckpointAsync(new FlowOrchestrationCheckpoint { FlowId = "flow-a", CorrelationKey = "k1" }, CancellationToken.None);
        await store.UpsertRetryStateAsync(new FlowRetryState { FlowId = "flow-a", ExecutionId = "e1", StageId = "augment:0" }, CancellationToken.None);

        await store.DeleteFlowAsync("flow-a", CancellationToken.None);

        var state = store.GetState();
        Assert.DoesNotContain(state.Pipelines, pipeline => pipeline.Id == "flow-a");
        Assert.DoesNotContain(state.OrchestrationCheckpoints, checkpoint => checkpoint.FlowId == "flow-a");
        Assert.DoesNotContain(state.PendingRetries, retry => retry.FlowId == "flow-a");
    }

    [Fact]
    public async Task UpsertRetryStateAsync_SameStage_ReplacesRatherThanDuplicates()
    {
        var store = CreateStore();
        await store.UpsertRetryStateAsync(new FlowRetryState { FlowId = "flow-a", ExecutionId = "e1", StageId = "augment:0", AttemptsMade = 1 }, CancellationToken.None);
        await store.UpsertRetryStateAsync(new FlowRetryState { FlowId = "flow-a", ExecutionId = "e1", StageId = "augment:0", AttemptsMade = 2 }, CancellationToken.None);

        var state = store.GetState();
        var match = Assert.Single(state.PendingRetries);
        Assert.Equal(2, match.AttemptsMade);
    }

    [Fact]
    public async Task DeleteAllRetryStateForExecutionAsync_RemovesOnlyMatchingExecution()
    {
        var store = CreateStore();
        await store.UpsertRetryStateAsync(new FlowRetryState { FlowId = "flow-a", ExecutionId = "e1", StageId = "augment:0" }, CancellationToken.None);
        await store.UpsertRetryStateAsync(new FlowRetryState { FlowId = "flow-a", ExecutionId = "e2", StageId = "augment:0" }, CancellationToken.None);

        await store.DeleteAllRetryStateForExecutionAsync("flow-a", "e1", CancellationToken.None);

        var state = store.GetState();
        var remaining = Assert.Single(state.PendingRetries);
        Assert.Equal("e2", remaining.ExecutionId);
    }

    [Fact]
    public async Task SetConfigValueAsync_ThenDeleteConfigValueAsync_RoundTrips()
    {
        var store = CreateStore();
        await store.SetConfigValueAsync("ftp-host", "sftp.example.com", CancellationToken.None);
        Assert.Equal("sftp.example.com", store.GetState().ConfigValues["ftp-host"]);

        await store.DeleteConfigValueAsync("ftp-host", CancellationToken.None);
        Assert.False(store.GetState().ConfigValues.ContainsKey("ftp-host"));
    }

    [Fact]
    public async Task ConditionalConfigUpdate_RejectsStaleAndMissingValuesAndPersistsOneWinner()
    {
        var store = CreateStore();
        var token = TestContext.Current.CancellationToken;
        await store.SetConfigValueAsync("biztalk-map.example", "original", token);
        var writes = await Task.WhenAll(
            store.TrySetConfigValueAsync("biztalk-map.example", "original", "first", token),
            store.TrySetConfigValueAsync("biztalk-map.example", "original", "second", token));
        Assert.Single(writes, success => success);
        var winner = store.GetState().ConfigValues["biztalk-map.example"];
        Assert.Contains(winner, new[] { "first", "second" });
        Assert.Equal(winner, CreateStore().GetState().ConfigValues["biztalk-map.example"]);
        Assert.False(await store.TrySetConfigValueAsync("biztalk-map.example", "original", "stale", token));
        await store.DeleteConfigValueAsync("biztalk-map.example", token);
        Assert.False(await store.TrySetConfigValueAsync("biztalk-map.example", winner, "resurrected", token));
        Assert.False(store.GetState().ConfigValues.ContainsKey("biztalk-map.example"));
    }

    [Fact]
    public async Task RevisionCheckedConfigUpdate_RejectsRevertsRecreationAndRestoreAcrossRestart()
    {
        var token = TestContext.Current.CancellationToken;
        var store = CreateStore();
        await store.SetConfigValueAsync("map", "original", token);
        var originalRevision = store.GetState().ConfigRevisions["map"];
        Assert.NotEqual(Guid.Empty, originalRevision);
        Assert.Equal(originalRevision, CreateStore().GetState().ConfigRevisions["MAP"]);
        await store.SetConfigValueAsync("other", "unrelated", token);
        Assert.Equal(originalRevision, store.GetState().ConfigRevisions["map"]);
        await store.SetConfigValueAsync("map", "changed", token);
        await store.SetConfigValueAsync("map", "original", token);
        Assert.Null(await store.TrySetConfigValueAtRevisionAsync("map", originalRevision, "draft", token));
        var currentRevision = store.GetState().ConfigRevisions["map"];
        Assert.Equal(currentRevision, CreateStore().GetState().ConfigRevisions["map"]);
        var results = await Task.WhenAll(
            store.TrySetConfigValueAtRevisionAsync("map", currentRevision, "first", token),
            store.TrySetConfigValueAtRevisionAsync("MAP", currentRevision, "second", token));
        var winner = Assert.Single(results, revision => revision.HasValue)!.Value;
        Assert.Equal(winner, CreateStore().GetState().ConfigRevisions["map"]);
        var value = store.TryGetConfigValue("map")!;
        await store.DeleteConfigValueAsync("map", token);
        await store.SetConfigValueAsync("map", value, token);
        Assert.Null(await store.TrySetConfigValueAtRevisionAsync("map", winner, "draft", token));
        var beforeRestore = store.GetState().ConfigRevisions["map"];
        await store.RestoreWorkspaceAsync(store.GetState(), true, token);
        Assert.Null(await store.TrySetConfigValueAtRevisionAsync("map", beforeRestore, "draft", token));
        Assert.Equal(store.GetState().ConfigRevisions["map"], CreateStore().GetState().ConfigRevisions["map"]);
    }

    [Fact]
    public async Task RevisionCheckedConfigUpdate_FailedPersistenceDoesNotPublishRevision()
    {
        var token = TestContext.Current.CancellationToken;
        var protector = new FailingProtector();
        var store = CreateStore(protector: protector);
        await store.SetConfigValueAsync("map", "original", token);
        var revision = store.GetState().ConfigRevisions["map"];
        protector.OnProtect = () => throw new IOException("Injected persistence failure.");
        await Assert.ThrowsAsync<IOException>(() => store.TrySetConfigValueAtRevisionAsync("map", revision, "draft", token));
        Assert.Equal(revision, store.GetState().ConfigRevisions["map"]);
        Assert.Equal(revision, CreateStore().GetState().ConfigRevisions["map"]);
        Assert.Equal("original", store.TryGetConfigValue("map"));
    }

    [Fact]
    public async Task LegacyConfigWithoutRevision_IsAssignedAndPersistsOnNextWrite()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_tempDirectory);
        await File.WriteAllTextAsync(Path.Combine(_tempDirectory, "mulse-runtime.json"), "{\"configValues\":{\"map\":\"original\"}}", token);
        var store = CreateStore();
        var revision = store.GetState().ConfigRevisions["map"];
        Assert.NotEqual(Guid.Empty, revision);
        await store.SetConfigValueAsync("other", "value", token);
        Assert.Equal(revision, CreateStore().GetState().ConfigRevisions["map"]);
    }

    [Fact]
    public async Task ConditionalConfigCreation_OnlyOneWriterWinsAndExistingEditsSurviveRestart()
    {
        var store = CreateStore();
        var token = TestContext.Current.CancellationToken;
        var writes = await Task.WhenAll(
            store.TryAddConfigValueAsync("biztalk-map.example", "first", token),
            store.TryAddConfigValueAsync("BIZTALK-MAP.EXAMPLE", "second", token));
        Assert.Single(writes, success => success);
        var winner = store.TryGetConfigValue("biztalk-map.example");
        Assert.Contains(winner, new[] { "first", "second" });
        Assert.Equal(winner, CreateStore().TryGetConfigValue("biztalk-map.example"));
        await store.SetConfigValueAsync("biztalk-map.example", "user edit", token);
        Assert.False(await store.TryAddConfigValueAsync("biztalk-map.example", "imported", token));
        Assert.Equal("user edit", CreateStore().TryGetConfigValue("biztalk-map.example"));
    }

    [Fact]
    public async Task ConditionalConfigCreation_FailedPersistenceDoesNotPublish()
    {
        var protector = new FailingProtector();
        var store = CreateStore(protector: protector);
        protector.OnProtect = () => throw new IOException("Injected persistence failure.");
        await Assert.ThrowsAsync<IOException>(() => store.TryAddConfigValueAsync("biztalk-map.example", "imported", TestContext.Current.CancellationToken));
        Assert.Null(store.TryGetConfigValue("biztalk-map.example"));
        Assert.Null(CreateStore().TryGetConfigValue("biztalk-map.example"));
    }

    [Fact]
    public async Task ImportedCreation_CommitsTogetherAndRejectsDuplicateOrStaleSnapshots()
    {
        var token = TestContext.Current.CancellationToken;
        var store = CreateStore();
        await store.SetConfigValueAsync("shared", "user edit", token);
        var snapshot = store.GetState().ConfigValues;
        var values = new Dictionary<string, string> { ["shared"] = "imported", ["new-map"] = "new" };
        ImportedFlowCreation Creation(string id) => new(new() { Id = id }, snapshot, values);
        var results = await Task.WhenAll(store.TryCreateImportedFlowAsync(Creation("first"), token), store.TryCreateImportedFlowAsync(Creation("second"), token));
        Assert.Single(results, result => result);
        var persisted = CreateStore().GetState();
        Assert.Single(persisted.Pipelines);
        Assert.Equal("user edit", persisted.ConfigValues["shared"]);
        Assert.Equal("new", persisted.ConfigValues["new-map"]);
        Assert.False(await store.TryCreateImportedFlowAsync(new(persisted.Pipelines[0], persisted.ConfigValues, new Dictionary<string, string> { ["leaked"] = "no" }), token));
        Assert.False(store.GetState().ConfigValues.ContainsKey("leaked"));
        Assert.False(await store.TryCreateImportedFlowAsync(Creation("third"), token));
    }

    [Fact]
    public async Task ImportedCreation_FailedPersistenceDoesNotPublishFlowOrConfig()
    {
        var token = TestContext.Current.CancellationToken;
        var protector = new FailingProtector();
        var store = CreateStore(protector: protector);
        protector.OnProtect = () => throw new IOException("Injected persistence failure.");
        var creation = new ImportedFlowCreation(new() { Id = "imported" }, store.GetState().ConfigValues, new Dictionary<string, string> { ["map"] = "new" });
        await Assert.ThrowsAsync<IOException>(() => store.TryCreateImportedFlowAsync(creation, token));
        Assert.Empty(store.GetState().Pipelines);
        Assert.Empty(store.GetState().ConfigValues);
        Assert.Empty(CreateStore().GetState().Pipelines);
        Assert.Empty(CreateStore().GetState().ConfigValues);
    }

    [Fact]
    public async Task ImportedUpdate_CommitsFlowAndValuesTogetherAndRejectsStaleSnapshots()
    {
        var token = TestContext.Current.CancellationToken;
        var store = CreateStore();
        await store.UpsertFlowAsync(new() { Id = "flow-a", Name = "original" }, token);
        await store.SetConfigValueAsync("map", "original", token);
        var original = Assert.Single(store.GetState().Pipelines);
        var changed = new PipelineDefinition { Id = "flow-a", Name = "updated" };
        var update = new ImportedFlowUpdate(original, changed, [new("map", "original", "updated"), new("new-map", null, "new")]);
        Assert.True(await store.TryApplyImportedFlowUpdateAsync(update, token));
        var persisted = CreateStore().GetState();
        Assert.Equal("updated", Assert.Single(persisted.Pipelines).Name);
        Assert.Equal("updated", persisted.ConfigValues["map"]);
        Assert.Equal("new", persisted.ConfigValues["new-map"]);
        Assert.False(await store.TryApplyImportedFlowUpdateAsync(update, token));
        var staleConfig = new ImportedFlowUpdate(persisted.Pipelines[0], new() { Id = "flow-a", Name = "wrong" }, [new("map", "original", "wrong")]);
        Assert.False(await store.TryApplyImportedFlowUpdateAsync(staleConfig, token));
        Assert.Equal("updated", Assert.Single(CreateStore().GetState().Pipelines).Name);
        Assert.Equal("updated", store.TryGetConfigValue("map"));
    }

    [Fact]
    public async Task ImportedUpdate_RejectsRevertedConfigurationRevision()
    {
        var token = TestContext.Current.CancellationToken;
        var store = CreateStore();
        await store.UpsertFlowAsync(new() { Id = "flow-a", Name = "original" }, token);
        await store.SetConfigValueAsync("map", "original", token);
        var snapshot = store.GetState();
        var update = new ImportedFlowUpdate(Assert.Single(snapshot.Pipelines), new() { Id = "flow-a", Name = "updated" },
            [new("map", "original", "updated", snapshot.ConfigRevisions["map"])]);
        await store.SetConfigValueAsync("map", "changed", token);
        await store.SetConfigValueAsync("map", "original", token);
        Assert.False(await store.TryApplyImportedFlowUpdateAsync(update, token));
        Assert.Equal("original", Assert.Single(CreateStore().GetState().Pipelines).Name);
        Assert.Equal("original", store.TryGetConfigValue("map"));
        var validated = store.GetState();
        await store.SetConfigValueAsync("unrelated", "changed after validation", token);
        var staleValidation = new ImportedFlowUpdate(Assert.Single(validated.Pipelines), new() { Id = "flow-a", Name = "updated" },
            [new("map", "original", "updated", validated.ConfigRevisions["map"])], validated.ConfigValues);
        Assert.False(await store.TryApplyImportedFlowUpdateAsync(staleValidation, token));
        Assert.Equal("original", Assert.Single(store.GetState().Pipelines).Name);
        Assert.Equal("original", store.TryGetConfigValue("map"));
    }

    [Fact]
    public async Task ImportedUpdate_ConcurrentUpdatesHaveOneWinner()
    {
        var token = TestContext.Current.CancellationToken;
        var store = CreateStore();
        await store.UpsertFlowAsync(new() { Id = "flow-a", Name = "original" }, token);
        await store.SetConfigValueAsync("map", "original", token);
        var original = Assert.Single(store.GetState().Pipelines);
        ImportedFlowUpdate Update(string value) => new(original, new() { Id = "flow-a", Name = value }, [new("map", "original", value)]);
        var results = await Task.WhenAll(store.TryApplyImportedFlowUpdateAsync(Update("first"), token), store.TryApplyImportedFlowUpdateAsync(Update("second"), token));
        Assert.Single(results, result => result);
        var persisted = CreateStore().GetState();
        var winner = Assert.Single(persisted.Pipelines).Name;
        Assert.Contains(winner, new[] { "first", "second" });
        Assert.Equal(winner, persisted.ConfigValues["map"]);
    }

    [Fact]
    public async Task ImportedUpdate_FailedPersistenceDoesNotPublishFlowOrConfig()
    {
        var token = TestContext.Current.CancellationToken;
        var protector = new FailingProtector();
        var store = CreateStore(protector: protector);
        await store.UpsertFlowAsync(new() { Id = "flow-a", Name = "original" }, token);
        await store.SetConfigValueAsync("map", "original", token);
        var update = new ImportedFlowUpdate(Assert.Single(store.GetState().Pipelines), new() { Id = "flow-a", Name = "updated" }, [new("map", "original", "updated")]);
        protector.OnProtect = () => throw new IOException("Injected persistence failure.");
        await Assert.ThrowsAsync<IOException>(() => store.TryApplyImportedFlowUpdateAsync(update, token));
        Assert.Equal("original", Assert.Single(store.GetState().Pipelines).Name);
        var persisted = CreateStore().GetState();
        Assert.Equal("original", Assert.Single(persisted.Pipelines).Name);
        Assert.Equal("original", persisted.ConfigValues["map"]);
    }

    [Fact]
    public void GetState_ReturnsIndependentCopy_MutatingItDoesNotAffectStore()
    {
        var store = CreateStore(new MulseOptions { Pipelines = [new PipelineDefinition { Id = "flow-a" }] });

        var firstCopy = store.GetState();
        firstCopy.Pipelines.Clear();

        Assert.Single(store.GetState().Pipelines);
    }
}
