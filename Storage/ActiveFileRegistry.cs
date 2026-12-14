namespace PdfStudioApi.Storage;

public sealed class ActiveFileRegistry
{
    private readonly object _lock = new();

    private readonly HashSet<string> _activeFiles;
    private readonly HashSet<string> _cleanupClaims;

    public ActiveFileRegistry()
    {
        StringComparer comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        _activeFiles = new HashSet<string>(comparer);
        _cleanupClaims = new HashSet<string>(comparer);
    }

    public IDisposable RegisterActiveFile(string path)
    {
        string normalizedPath = NormalizePath(path);

        lock (_lock)
        {
            if (_cleanupClaims.Contains(normalizedPath))
            {
                throw new InvalidOperationException(
                    "The file is currently claimed for cleanup."
                );
            }

            if (!_activeFiles.Add(normalizedPath))
            {
                throw new InvalidOperationException(
                    "The file is already registered as active."
                );
            }
        }

        return new OwnershipLease(
            () => ReleaseActiveFile(normalizedPath)
        );

        //Instead of requiring callers to remember the file path and manually unregister it, we return an object representing ownership.
        // When that object is disposed, ownership is released.
    }

    public IDisposable? TryClaimForCleanup(string path)
    {
        string normalizedPath = NormalizePath(path);

        lock (_lock)
        {
            if (_activeFiles.Contains(normalizedPath))
            {
                return null;
            }

            if (!_cleanupClaims.Add(normalizedPath))
            {
                return null;
            }
        }

        return new OwnershipLease(
            () => ReleaseCleanupClaim(normalizedPath)
        );
    }

    private void ReleaseActiveFile(string path)
    {
        lock (_lock)
        {
            _activeFiles.Remove(path);
        }
    }

    private void ReleaseCleanupClaim(string path)
    {
        lock (_lock)
        {
            _cleanupClaims.Remove(path);
        }
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException(
                "File path cannot be empty.",
                nameof(path)
            );
        }

        return Path.GetFullPath(path);
    }

    private sealed class OwnershipLease : IDisposable
    {
        private Action? _release;

        //  _release stores the operation that releases ownership.

        public OwnershipLease(Action release)
        {
            _release = release;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _release, null)?.Invoke();
            // Atomically retrieves the release delegate and sets _release to null.
            // Only the first Dispose() call receives the delegate and executes it;
            // subsequent calls (even from concurrent threads) receive null.
            // This guarantees that the ownership-release operation executes at most once.
        }
    }
}