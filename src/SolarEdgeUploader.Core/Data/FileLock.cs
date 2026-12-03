namespace SolarEdgeUploader.Core.Data;

/// <summary>
/// A cross-process lock: an exclusively opened <c>.lock</c> file. Used so the service and a command run at the same
/// time (e.g. <c>test</c> or <c>authorize</c>) never interleave a read-change-save of the same state file.
/// </summary>
public sealed class FileLock : IDisposable
{
    private readonly FileStream _stream;

    private FileLock(FileStream stream) => _stream = stream;

    /// <summary>Waits (up to <paramref name="timeout"/>, default 30 s) for the lock.</summary>
    public static FileLock Acquire(string lockPath, TimeSpan? timeout = null)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(lockPath))!;
        Directory.CreateDirectory(dir);
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (true)
        {
            try
            {
                return new FileLock(new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }
        }
    }

    public void Dispose() => _stream.Dispose();
}
