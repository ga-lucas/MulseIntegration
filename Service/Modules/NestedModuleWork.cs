using Service.Execution;

namespace Service.Modules;

internal static class NestedModuleWork
{
    public static async Task<TResult> InvokeAsync<TModule, TResult>(ModuleLease<TModule> lease, FlowExecutionContext context,
        Func<TModule, Task<TResult>> invoke, CancellationToken cancellationToken) where TModule : class, IModule
    {
        FlowDurabilityException? failure = null;
        try
        {
            return await FlowRuntime.InvokeAndDrainStageAsync(context, () => invoke(lease.Module), cancellationToken).ConfigureAwait(false);
        }
        catch (FlowDurabilityException exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            try { await lease.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) when (failure is not null)
            {
                throw new FlowDurabilityException("Nested module work did not drain safely and its lease cleanup also failed; inspect before recovery.",
                    new AggregateException(failure, cleanup));
            }
        }
    }
}
