namespace Service.Execution;

internal sealed class WorkerPackageGeneration
{
    private readonly object _gate = new();
    private readonly StagedWorkerPackage _package;
    private int _leases;
    private bool _retired;
    private bool _deleted;

    private WorkerPackageGeneration(StagedWorkerPackage package) => _package = package;

    public static async Task<WorkerPackageGeneration> StageAsync(string packageId, string generation, string sourceDirectory,
        string stagingRoot, IReadOnlyList<WorkerPackageFile> files, CancellationToken cancellationToken)
        => new(await WorkerPackageStager.StageAsync(packageId, generation, sourceDirectory, stagingRoot, files, cancellationToken).ConfigureAwait(false));

    internal Lease Acquire()
    {
        lock (_gate)
        {
            if (_retired) throw new InvalidOperationException("The package generation is retired.");
            _leases = checked(_leases + 1);
            return new Lease(this, _package);
        }
    }

    public void Retire()
    {
        lock (_gate) _retired = true;
    }

    public bool TryDelete()
    {
        lock (_gate)
        {
            if (!_retired) throw new InvalidOperationException("Retire the package generation before deleting it.");
            if (_deleted) return true;
            if (_leases != 0) return false;
            Directory.Delete(_package.DirectoryPath, recursive: true);
            _deleted = true;
            return true;
        }
    }

    internal sealed class Lease : IDisposable
    {
        private WorkerPackageGeneration? _owner;
        public StagedWorkerPackage Package { get; }

        internal Lease(WorkerPackageGeneration owner, StagedWorkerPackage package)
        {
            _owner = owner;
            Package = package;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;
            lock (owner._gate) owner._leases--;
        }
    }
}
