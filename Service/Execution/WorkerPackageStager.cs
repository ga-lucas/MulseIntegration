using System.Security.Cryptography;

namespace Service.Execution;

internal sealed record WorkerPackageFile(string RelativePath, long Length, string Sha256);
internal sealed record StagedWorkerPackage(string PackageId, string Generation, string DirectoryPath, string AssemblyPath);

internal static class WorkerPackageStager
{
    internal const int MaxFiles = 4096;
    internal const long MaxBytes = 512L * 1024 * 1024;

    public static async Task<StagedWorkerPackage> StageAsync(string packageId, string generation, string sourceDirectory,
        string stagingRoot, IReadOnlyList<WorkerPackageFile> files, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(generation);
        ArgumentNullException.ThrowIfNull(files);
        if (packageId.Length > 256 || generation.Length > 128)
            throw new ArgumentException("Package ID or generation exceeds the worker protocol limit.");
        if (!Path.IsPathFullyQualified(sourceDirectory) || !Directory.Exists(sourceDirectory))
            throw new ArgumentException("An existing absolute source directory is required.", nameof(sourceDirectory));
        if (!Path.IsPathFullyQualified(stagingRoot) || !Directory.Exists(stagingRoot))
            throw new ArgumentException("An existing absolute staging directory is required.", nameof(stagingRoot));
        if (files.Count is 0 or > MaxFiles) throw new InvalidDataException("Invalid package manifest file count.");

        var entries = new List<(string[] Segments, long Length, byte[] Hash)>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in files)
        {
            if (file is null || string.IsNullOrEmpty(file.RelativePath) || file.RelativePath.Length > 4096)
                throw new InvalidDataException("Invalid package manifest path.");
            var segments = file.RelativePath.Split('/');
            if (segments.Any(segment => segment.Length is 0 or > 255 || segment is "." or ".."
                || segment.EndsWith(' ') || segment.EndsWith('.')
                || segment.Any(character => char.IsControl(character) || "\\:<>\"|?*".Contains(character))))
                throw new InvalidDataException("Invalid package manifest path.");
            if (!paths.Add(file.RelativePath)) throw new InvalidDataException("Duplicate package manifest path.");
            if (file.Length < 0 || file.Length > MaxBytes - total) throw new InvalidDataException("Package manifest exceeds its byte limit.");
            total += file.Length;
            if (file.Sha256 is null || file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid package file digest.");
            entries.Add((segments, file.Length, Convert.FromHexString(file.Sha256)));
        }
        var assemblyName = packageId + ".dll";
        if (!entries.Any(entry => entry.Segments.Length == 1 && string.Equals(entry.Segments[0], assemblyName, StringComparison.Ordinal)))
            throw new InvalidDataException("The package manifest must include its main assembly at the root.");
        cancellationToken.ThrowIfCancellationRequested();
        if ((File.GetAttributes(sourceDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The package source directory cannot be a symbolic link.");

        var temporary = Path.Combine(stagingRoot, "staging-" + Guid.NewGuid().ToString("N"));
        var published = Path.Combine(stagingRoot, "generation-" + Guid.NewGuid().ToString("N"));
        var result = new StagedWorkerPackage(packageId, generation, published, Path.Combine(published, assemblyName));
        Directory.CreateDirectory(temporary);
        try
        {
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = sourceDirectory;
                var destination = temporary;
                foreach (var segment in entry.Segments)
                {
                    source = Path.Combine(source, segment);
                    destination = Path.Combine(destination, segment);
                    if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("Package manifest paths cannot traverse symbolic links.");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[65536];
                long remaining = entry.Length;
                while (remaining > 0)
                {
                    var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
                    if (read == 0) throw new InvalidDataException("Package file is shorter than its manifest length.");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    remaining -= read;
                }
                if (await input.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0
                    || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), entry.Hash))
                    throw new InvalidDataException("Package file does not match its manifest.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(temporary, published);
        }
        catch (Exception exception)
        {
            try { Directory.Delete(temporary, recursive: true); }
            catch (Exception cleanupException)
            {
                throw new AggregateException("Package staging failed and its temporary directory could not be removed.", exception, cleanupException);
            }
            throw;
        }
        return result;
    }
}
