namespace SolarEdgeUploader.Core.Config;

/// <summary>
/// Decides whether a folder can be the data folder. The program takes ownership of that folder and locks everyone but
/// Administrators and SYSTEM out of it and everything inside, so it must never be a drive, a Windows folder or a folder
/// that's used for something else.
/// </summary>
public static class DataFolder
{
    private const string Advice = "Use a folder of its own, e.g. C:\\ProgramData\\SolarEdgeUploader or D:\\Application\\SolarEdgeUploader\\data: "
                                  + "it gets locked to Administrators and SYSTEM, with everything in it.";

    /// <summary>Files this program only ever creates in its data folder. Either one shows the folder is already in use by it.</summary>
    private static readonly string[] Signature = ["tokens.dat", "credits.json"];

    /// <summary>Why this path can't be the data folder, whatever it contains; null if it can.</summary>
    /// <param name="path">A full path.</param>
    /// <param name="system">Windows' own folders; the PC's when null.</param>
    public static string? PathProblem(string path, SystemFolders? system = null)
    {
        system ??= SystemFolders.OfThisPc();
        var folder = Normalise(path);
        if (Same(folder, Normalise(Path.GetPathRoot(folder)!)))
            return $"DataDirectory can't be a whole drive ({path}). {Advice}";
        if (system.Windows is { } windows && IsSameOrInside(folder, windows))
            return $"DataDirectory can't be in the Windows folder ({path}). {Advice}";
        if (system.Shared.Any(s => Same(folder, Normalise(s))))
            return $"DataDirectory can't be a folder that Windows or other programs use ({path}). {Advice}";
        // C:\Users itself, and each person's own folder in it.
        if (system.Users is { } users && (Same(folder, Normalise(users)) || Same(Path.GetDirectoryName(folder), Normalise(users))))
            return $"DataDirectory can't be a user's whole folder ({path}). {Advice}";
        return null;
    }

    /// <summary>
    /// Why an existing folder can't become the data folder: it holds something this program didn't put there. Null if it's
    /// missing, empty, already in use by this program, or can't be listed (a command that isn't run as administrator).
    /// </summary>
    /// <param name="path">A full path.</param>
    /// <param name="own">The config file and log folder, which are allowed in it.</param>
    public static string? ContentsProblem(string path, params string[] own)
    {
        List<string> entries;
        try
        {
            if (!Directory.Exists(path)) return null;
            entries = [.. Directory.EnumerateFileSystemEntries(path)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        // A folder that's already in use was locked long ago, so an extra file in it mustn't stop the service.
        if (entries.Any(e => Signature.Contains(Path.GetFileName(e), StringComparer.OrdinalIgnoreCase))) return null;
        var other = entries.Where(e => !IsOwnName(Path.GetFileName(e)) && !own.Any(o => Same(Normalise(o), Normalise(e))))
            .Select(e => Path.GetFileName(e)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        return other.Count == 0 ? null
            : $"DataDirectory ({path}) already holds other files or folders ({string.Join(", ", other.Take(3))}{(other.Count > 3 ? ", ..." : "")}). {Advice}";
    }

    private static bool IsOwnName(string name) =>
        name.ToLowerInvariant() is "logs" or "update-check.json" or "desktop.ini" or "thumbs.db"
        || name.StartsWith("site-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("pvoutput-", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith('.') && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

    private static string Normalise(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsSameOrInside(string path, string folder)
    {
        var (p, f) = (Normalise(path), Normalise(folder));
        return Same(p, f) || p.StartsWith(Path.EndsInDirectorySeparator(f) ? f : f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Folders that belong to Windows. Null or missing where there's no such folder (not on Windows).</summary>
/// <param name="Windows">C:\Windows: nothing in it can be used either.</param>
/// <param name="Shared">Program Files and ProgramData: a folder inside them is fine.</param>
/// <param name="Users">C:\Users.</param>
public sealed record SystemFolders(string? Windows, IReadOnlyList<string> Shared, string? Users)
{
    public static SystemFolders OfThisPc()
    {
        if (!OperatingSystem.IsWindows()) return new SystemFolders(null, [], null);
        string[] shared =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        ];
        // The public folder, not the current user's profile: SYSTEM's own profile is inside the Windows folder.
        var publicFolder = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments));
        return new SystemFolders(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows) is { Length: > 0 } w ? w : null,
            [.. shared.Where(s => s.Length > 0)],
            Path.GetDirectoryName(publicFolder));
    }
}
