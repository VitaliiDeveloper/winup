namespace Winup.Core;

/// <summary>
/// One cleanup at a time, across the app and every command line: a file in winup's folder held open with no
/// sharing. Windows lets go of it when the process ends, however it ends, so a crash never leaves it stuck.
/// </summary>
public static class RunLock
{
    private const int ErrorSharingViolation = 32;

    /// <summary>
    /// The lock, to dispose when the cleanup ends; null while another winup is cleaning.
    /// Any other problem (winup's folder cannot be made or written) is thrown, not mistaken for another winup.
    /// </summary>
    public static IDisposable? TryAcquire(PathEnvironment env)
    {
        Directory.CreateDirectory(env.DataDir);
        var file = Path.Combine(env.DataDir, "cleaning.lock");
        try
        {
            return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException e) when ((e.HResult & 0xFFFF) == ErrorSharingViolation) { return null; }
        // the one that just finished is deleting it: still taken for a moment
        catch (UnauthorizedAccessException) when (File.Exists(file)) { return null; }
    }
}
