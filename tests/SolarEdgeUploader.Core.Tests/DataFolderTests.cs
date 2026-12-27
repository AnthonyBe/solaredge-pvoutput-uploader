using SolarEdgeUploader.Core.Config;

namespace SolarEdgeUploader.Core.Tests;

/// <summary>The data folder gets locked to Administrators and SYSTEM, so a wrong one would lock people out of their own files.</summary>
public class DataFolderTests
{
    private static string Root => Path.GetPathRoot(Path.GetTempPath())!;

    private static readonly SystemFolders Pc = new(
        Path.Combine(Root, "Windows"),
        [Path.Combine(Root, "Program Files"), Path.Combine(Root, "ProgramData")],
        Path.Combine(Root, "Users"));

    private static string At(string relative) => Path.Combine([Root, .. relative.Split('/')]);

    [Theory]
    [InlineData("", "whole drive")]
    [InlineData("Windows", "Windows folder")]
    [InlineData("windows/Temp/uploader", "Windows folder")]
    [InlineData("Program Files", "other programs use")]
    [InlineData("ProgramData/", "other programs use")]
    [InlineData("ProgramData/x/..", "other programs use")]
    [InlineData("Users", "user's whole folder")]
    [InlineData("Users/Pat", "user's whole folder")]
    public void Folders_that_must_never_be_locked_are_refused(string path, string why) =>
        Assert.Contains(why, DataFolder.Problem(At(path), [], Pc), StringComparison.Ordinal);

    [Theory]
    [InlineData("ProgramData/SolarEdgeUploader")]
    [InlineData("Application/SolarEdgeUploader/data")]
    [InlineData("WindowsApps")]
    [InlineData("Users/Pat/uploader")]
    public void Any_other_folder_is_allowed(string path) => Assert.Null(DataFolder.Problem(At(path), [], Pc));

    [Fact]
    public void This_pcs_own_system_folders_are_refused()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var folder in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.UserProfile })
            Assert.NotNull(DataFolder.Problem(Environment.GetFolderPath(folder), []));
    }

    [Fact]
    public void A_missing_or_empty_folder_is_allowed()
    {
        using var dir = new TempDir();
        Assert.Null(DataFolder.Problem(Path.Combine(dir.Path, "missing"), []));
        Assert.Null(DataFolder.Problem(Directory.CreateDirectory(Path.Combine(dir.Path, "empty")).FullName, []));
    }

    [Fact]
    public void Something_that_cannot_be_listed_is_refused()
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "file");
        File.WriteAllText(file, "");
        Assert.Contains("can't be checked", DataFolder.Problem(file, []), StringComparison.Ordinal);
    }

    [Fact]
    public void A_folder_with_someone_elses_files_is_refused_and_names_them()
    {
        using var dir = new TempDir();
        foreach (var name in new[] { "d.txt", "a.txt", "b.txt" }) File.WriteAllText(Path.Combine(dir.Path, name), "");
        Directory.CreateDirectory(Path.Combine(dir.Path, "Other app"));

        var problem = DataFolder.Problem(dir.Path, []);

        Assert.Contains("(a.txt, b.txt, d.txt, ...)", problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tokens.dat")]
    [InlineData("credits.json")]
    public void A_folder_already_in_use_is_allowed_whatever_else_is_in_it(string signature)
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "notes.txt"), "");
        File.WriteAllText(Path.Combine(dir.Path, signature), "");
        Assert.Null(DataFolder.Problem(dir.Path, []));
        // Even one that would be refused today: an update mustn't stop a service that works.
        Assert.Null(DataFolder.Problem(dir.Path, [], new SystemFolders(dir.Path, [], null)));
    }

    [Theory]
    [InlineData("site-blog")]
    [InlineData("pvoutput-notes")]
    [InlineData("yarn.lock")]
    public void Names_that_only_look_like_ours_are_refused(string name)
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, name), "");
        Assert.Contains(name, DataFolder.Problem(dir.Path, []), StringComparison.Ordinal);
    }

    [Fact]
    public void What_the_program_itself_leaves_before_it_is_authorised_is_allowed()
    {
        using var dir = new TempDir();
        foreach (var name in new[] { "logs", "site-unauthorised", "site-1234567", "pvoutput-pvoutput.org-1" }) Directory.CreateDirectory(Path.Combine(dir.Path, name));
        foreach (var name in new[] { "update-check.json", "credits.json.lock", ".credits.json.0a1b.tmp" }) File.WriteAllText(Path.Combine(dir.Path, name), "");
        Assert.Null(DataFolder.Problem(dir.Path, []));
    }

    [Fact]
    public void The_config_file_and_log_folder_can_be_in_it_but_the_program_folder_cannot()
    {
        using var dir = new TempDir();
        var config = Path.Combine(dir.Path, "uploader.json");
        var log = Directory.CreateDirectory(Path.Combine(dir.Path, "my logs")).FullName;
        File.WriteAllText(config, "{}");
        Assert.Null(DataFolder.Problem(dir.Path, [config, log]));

        // e.g. DataDirectory D:\Application, with the program and its config in D:\Application\SolarEdgeUploader
        var program = Directory.CreateDirectory(Path.Combine(dir.Path, "SolarEdgeUploader")).FullName;
        Assert.NotNull(DataFolder.Problem(dir.Path, [config, log, Path.Combine(program, "uploader.json")]));
    }
}
