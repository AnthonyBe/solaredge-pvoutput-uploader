using System.Text.RegularExpressions;
using Microsoft.Win32;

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

    /// <summary>
    /// Why this folder can't be the data folder; null if it can. A folder this program already uses always can: it was
    /// locked when it was first used, and refusing it would stop a service that works.
    /// </summary>
    /// <param name="path">A full path.</param>
    /// <param name="own">The config file and log folder, which are allowed directly in it.</param>
    /// <param name="system">Windows' own folders; the PC's when null.</param>
    public static string? Problem(string path, IReadOnlyCollection<string> own, SystemFolders? system = null)
    {
        if (Signature.Any(name => File.Exists(Path.Combine(path, name)))) return null;
        return PathProblem(path, system ?? SystemFolders.OfThisPc()) ?? ContentsProblem(path, own);
    }

    private static string? PathProblem(string path, SystemFolders system)
    {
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

    private static string? ContentsProblem(string path, IReadOnlyCollection<string> own)
    {
        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(path);
        }
        catch (DirectoryNotFoundException) when (!File.Exists(path))
        {
            return null;   // Not Directory.Exists, which also says no to a folder this account can't look at.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Never lock a folder without knowing what's in it.
            return $"DataDirectory ({path}) can't be checked: {e.Message} Run this from an administrator PowerShell. If you did, use another folder.";
        }
        var other = entries.Where(e => !OwnName.IsMatch(Path.GetFileName(e)) && !own.Any(o => Same(Normalise(o), Normalise(e))))
            .Select(e => Path.GetFileName(e)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        return other.Count == 0 ? null
            : $"DataDirectory ({path}) already holds other files or folders ({string.Join(", ", other.Take(3))}{(other.Count > 3 ? ", ..." : "")}). {Advice}";
    }

    /// <summary>What the program can leave in its data folder before it has a credit count or any tokens, and Windows' own small files.</summary>
    private static readonly Regex OwnName = new(
        @"^(logs|update-check\.json|(tokens\.dat|credits\.json)\.lock|\..+\.tmp|site-(\d+|unauthorised)|pvoutput-[a-z0-9.-]+-\d+|desktop\.ini|thumbs\.db)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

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
        // Not worked out from the current user's profile: SYSTEM's own profile is inside the Windows folder.
        var users = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList", "ProfilesDirectory", null) as string;
        return new SystemFolders(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows) is { Length: > 0 } w ? w : null,
            [.. shared.Where(s => s.Length > 0)],
            string.IsNullOrWhiteSpace(users) ? null : users);
    }
}
