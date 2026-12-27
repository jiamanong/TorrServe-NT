using System.Threading;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Composition;

/// <summary>
/// W09.5-r5: in-process gate that serializes the metadata configuration
/// revision bump against the metadata store's atomic file commit. Both
/// <see cref="BumpRevision"/> and <see cref="TryCommitIfCurrent"/> are
/// synchronous and acquire the same internal lock, so the VM cannot
/// bump the revision between the store's check and its atomic
/// <c>File.Move</c>. Singleton.
/// </summary>
internal sealed class MetadataConfigurationGate : IMetadataConfigurationGate
{
    private readonly object _lock = new();
    private int _revision;

    public int CurrentRevision => Volatile.Read(ref _revision);

    public int BumpRevision()
    {
        // Returns the NEW value, matching Interlocked.Increment semantics.
        lock (_lock) { return ++_revision; }
    }

    public bool TryCommitIfCurrent(int expectedRevision, string tempPath, string finalPath)
    {
        lock (_lock)
        {
            if (Volatile.Read(ref _revision) != expectedRevision) return false;
            File.Move(tempPath, finalPath, overwrite: true);
            return true;
        }
    }
}
