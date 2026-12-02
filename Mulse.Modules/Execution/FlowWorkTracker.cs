namespace Mulse.Modules.Execution;

/// <summary>
/// Accounts for work and external effects explicitly registered by a cooperating plugin. This does not
/// discover unregistered tasks or independently verify a destination's response.
/// </summary>
public sealed class FlowWorkTracker
{
    private readonly object _sync = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closed;
    private int _active;
    private bool _uncertain;

    /// <summary>Registers work before starting it. Complete the lease only after the work has stopped.</summary>
    public WorkLease RegisterWork() => Register(false);

    /// <summary>
    /// Registers an external effect before invocation. Complete the lease only after a definitive destination
    /// response or independent evidence proves it settled or was not applied. Cancellation is not such evidence.
    /// </summary>
    public WorkLease RegisterExternalEffect() => Register(true);

    private WorkLease Register(bool externalEffect)
    {
        lock (_sync)
        {
            if (_closed) throw new InvalidOperationException("Work admission is closed for this execution.");
            checked { _active++; }
            return new WorkLease(this, externalEffect);
        }
    }

    /// <summary>
    /// Permanently closes registration and waits for registered work. Cancellation cancels only the wait, not
    /// the work; an abandoned or uncertain lease prevents a successful drain.
    /// </summary>
    public async Task CloseAndDrainAsync(CancellationToken cancellationToken = default)
    {
        Task drained;
        lock (_sync)
        {
            _closed = true;
            if (_active == 0) _drained.TrySetResult();
            drained = _drained.Task;
        }
        await drained.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            if (_uncertain) throw new InvalidOperationException("Registered work or an external effect has an uncertain outcome; the execution cannot be considered drained.");
        }
    }

    private void Leave(bool certain)
    {
        lock (_sync)
        {
            if (!certain) _uncertain = true;
            _active--;
            if (_closed && _active == 0) _drained.TrySetResult();
        }
    }

    public sealed class WorkLease : IDisposable
    {
        private FlowWorkTracker? _owner;
        private readonly bool _externalEffect;

        internal WorkLease(FlowWorkTracker owner, bool externalEffect)
        {
            _owner = owner;
            _externalEffect = externalEffect;
        }

        /// <summary>Records that registered local work stopped. This is not valid for an external effect.</summary>
        public void CompleteWork()
        {
            if (_externalEffect) throw new InvalidOperationException("An external effect requires an explicit settlement outcome.");
            Complete(true);
        }

        /// <summary>
        /// Records a definitive external outcome. The caller must independently verify the outcome; this method
        /// does not verify destination evidence. Use <see cref="MarkUncertain"/> if it is not definitive.
        /// </summary>
        public void ConfirmExternalEffectSettled()
        {
            if (!_externalEffect) throw new InvalidOperationException("This lease does not represent an external effect.");
            Complete(true);
        }

        /// <summary>Records that this work or effect could not be proven stopped and settled.</summary>
        public void MarkUncertain() => Complete(false);

        private void Complete(bool certain)
        {
            var owner = Interlocked.Exchange(ref _owner, null)
                ?? throw new InvalidOperationException("The work lease has already been completed.");
            owner.Leave(certain);
        }

        /// <summary>An undisclosed outcome is uncertain; disposal alone is not evidence of settlement.</summary>
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Leave(false);
    }
}
