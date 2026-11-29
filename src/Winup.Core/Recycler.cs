using System.Runtime.InteropServices;

namespace Winup.Core;

/// <summary>Where deleted things go. The real one is the Recycle Bin; tests move them into a fake bin.</summary>
public interface IRecycler
{
    /// <summary>Removes one file or folder. Returns null on success, otherwise why not.</summary>
    string? Recycle(string path);

    /// <summary>Removes several at once; one result per path, in order.</summary>
    IReadOnlyList<string?> RecycleMany(IReadOnlyList<string> paths) => paths.Select(Recycle).ToList();

    /// <summary>Why this would not go to the Recycle Bin but be deleted for good (too big, bin turned off), or null.</summary>
    string? CannotTake(string path, long bytes) => null;
}

/// <summary>Sends to the Recycle Bin with the Windows shell, the same way Explorer's Delete does.</summary>
public sealed class RecycleBin : IRecycler
{
    public string? Recycle(string path)
    {
        try
        {
            var (r, aborted) = Shell([path]);
            return Outcome(path, r, aborted);
        }
        catch (Exception e) { return e.Message; }
    }

    /// <summary>
    /// One shell call for the whole batch. The shell stops at the first file it cannot move; what is still there
    /// afterwards is reported, and the cleaner checks it again before trying it on its own.
    /// </summary>
    public IReadOnlyList<string?> RecycleMany(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return [];
        int r;
        bool aborted;
        try { (r, aborted) = Shell(paths); }
        catch (Exception e) { return paths.Select(p => Path.Exists(p) ? e.Message : null).ToList(); }
        return paths.Select(p => Outcome(p, r, aborted)).ToList();
    }

    public string? CannotTake(string path, long bytes)
    {
        string root;
        try { root = Path.GetPathRoot(Path.GetFullPath(path)) ?? ""; }
        catch { return null; }
        if (!_settings.TryGetValue(root, out var bin)) _settings[root] = bin = Settings(root);
        if (bin is null) return null; // unknown: the shell's own warning (FOF_WANTNUKEWARNING) is the last guard
        if (bin.Value.Nuke) return "the Recycle Bin is turned off on this drive";
        if (bin.Value.MaxBytes is long max && bytes > max) return "too big for the Recycle Bin";
        return null;
    }

    // read once per drive: a %TEMP% with thousands of entries asks for every one of them
    private readonly Dictionary<string, (bool Nuke, long? MaxBytes)?> _settings = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The Recycle Bin settings of a drive (Properties of the Recycle Bin, or the policy that turns it off), or null.</summary>
    private static (bool Nuke, long? MaxBytes)? Settings(string root)
    {
        try
        {
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            const string policy = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
            foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
            {
                using var p = hive.OpenSubKey(policy);
                if (p?.GetValue("NoRecycleFiles") is int off && off != 0) return (true, null);
            }
            var name = new System.Text.StringBuilder(64);
            if (!GetVolumeNameForVolumeMountPointW(root.EndsWith('\\') ? root : root + "\\", name, (uint)name.Capacity)) return null;
            // \\?\Volume{guid}\ → {guid}
            var s = name.ToString();
            int a = s.IndexOf('{'), b = s.IndexOf('}');
            if (a < 0 || b < a) return null;
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + s[a..(b + 1)]);
            if (key is null) return null;
            bool nuke = key.GetValue("NukeOnDelete") is int n && n != 0;
            long? max = key.GetValue("MaxCapacity") is int mb && mb > 0 ? mb * 1024L * 1024 : null;
            return (nuke, max);
        }
        catch { return null; }
    }

    private static string? Outcome(string path, int r, bool aborted)
    {
        if (!Path.Exists(path)) return null;
        if (aborted) return "cancelled";
        return r == 0 ? "still there (in use?)" : $"in use or not allowed (code 0x{r:X})";
    }

    private static (int Result, bool Aborted) Shell(IEnumerable<string> paths)
    {
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = string.Join("\0", paths) + "\0\0",
            // ALLOWUNDO: to the Recycle Bin. WANTNUKEWARNING: if something still cannot go there although
            // CannotTake let it through, Windows asks instead of silently deleting it for good.
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOF_WANTNUKEWARNING,
        };
        int r = SHFileOperationW(ref op);
        return (r, op.fAnyOperationsAborted);
    }

    private const uint FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x0004, FOF_NOCONFIRMATION = 0x0010, FOF_ALLOWUNDO = 0x0040, FOF_NOERRORUI = 0x0400, FOF_WANTNUKEWARNING = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, System.Text.StringBuilder volumeName, uint length);
}
