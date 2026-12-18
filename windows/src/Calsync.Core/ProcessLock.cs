namespace Calsync.Core;

/// <summary>
/// A lock file that keeps two processes of the same user (the tray app and a
/// scheduled <c>-Once</c> run, perhaps in different sessions on a terminal
/// server) from syncing at the same time. They share a machine ID, so the
/// calendar lease can't tell them apart.
/// </summary>
public static class ProcessLock
{
    /// <summary>The held lock, to dispose when done, or null if another process holds it.</summary>
    public static IDisposable? TryAcquire(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }
}
