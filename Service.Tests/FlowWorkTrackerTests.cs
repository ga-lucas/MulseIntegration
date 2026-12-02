using Mulse.Modules.Execution;

namespace Service.Tests;

public sealed class FlowWorkTrackerTests
{
    [Fact]
    public async Task DrainClosesAdmissionAndWaitsForWorkAndSettledEffect()
    {
        var tracker = new FlowWorkTracker();
        var work = tracker.RegisterWork();
        var effect = tracker.RegisterExternalEffect();
        var drain = tracker.CloseAndDrainAsync();
        Assert.False(drain.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => tracker.RegisterWork());
        Assert.Throws<InvalidOperationException>(() => tracker.RegisterExternalEffect());
        work.CompleteWork();
        Assert.False(drain.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => effect.CompleteWork());
        effect.ConfirmExternalEffectSettled();
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        await tracker.CloseAndDrainAsync();
        Assert.Throws<InvalidOperationException>(() => effect.ConfirmExternalEffectSettled());
    }

    [Fact]
    public async Task CancelledWaitDoesNotCancelWorkOrReopenAdmission()
    {
        var tracker = new FlowWorkTracker();
        var work = tracker.RegisterWork();
        using var cancellation = new CancellationTokenSource();
        var cancelledWait = tracker.CloseAndDrainAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWait);
        Assert.Throws<InvalidOperationException>(() => tracker.RegisterWork());
        var remaining = tracker.CloseAndDrainAsync();
        Assert.False(remaining.IsCompleted);
        work.CompleteWork();
        await remaining.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UncertainEffectOrAbandonedWorkNeverProducesSuccessfulDrain(bool external)
    {
        var tracker = new FlowWorkTracker();
        using var lease = external ? tracker.RegisterExternalEffect() : tracker.RegisterWork();
        var drain = tracker.CloseAndDrainAsync();
        if (external) lease.MarkUncertain();
        else lease.Dispose();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => drain);
        Assert.Contains("uncertain", exception.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => tracker.CloseAndDrainAsync());
        Assert.Throws<InvalidOperationException>(() => lease.MarkUncertain());
    }

    [Fact]
    public async Task AdmissionRaceDoesNotAllowWorkToEscapeDrain()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            var tracker = new FlowWorkTracker();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var admitted = Task.Run(async () =>
            {
                await start.Task;
                try { return tracker.RegisterWork(); }
                catch (InvalidOperationException) { return null; }
            });
            var closing = Task.Run(async () =>
            {
                await start.Task;
                await tracker.CloseAndDrainAsync();
            });
            start.SetResult();
            var lease = await admitted.WaitAsync(TimeSpan.FromSeconds(5));
            if (lease is not null)
            {
                Assert.False(closing.IsCompleted);
                lease.CompleteWork();
            }
            await closing.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
