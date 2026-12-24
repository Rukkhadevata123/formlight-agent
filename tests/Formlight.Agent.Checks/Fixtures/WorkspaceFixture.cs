using System.Diagnostics;
using Formlight.Agent.Tools.Local;
using Formlight.Execution;

namespace Formlight.Agent.Checks.Fixtures;

// Use identical files in independent roots for the in-process and server adapters.
internal sealed class WorkspaceFixture : IDisposable
{
    internal static readonly string[] HistoryTools = ["search_history", "read_history", "ask_user"];
    internal static readonly string[] AskTools = ["read_file", "find_files", "search_text", "bash", "read_output"];

    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("formlight-agent-");
    internal string Home => _home.FullName;
    internal string Settings => Path.Combine(Home, "settings.json");
    internal string First => Path.Combine(Home, "工作区甲");
    internal string Second => Path.Combine(Home, "工作区乙");
    internal string History => Path.Combine(Home, "history");

    internal void PrepareFiles()
    {
        Seed(First, "甲");
        Seed(Second, "乙");
    }

    internal async Task PrepareAsync(CancellationToken token)
    {
        PrepareFiles();
        var git = new ProcessStartInfo("git")
        {
            ArgumentList = { "init", "-q", "-b", "sample", First },
            InheritedHandles = []
        };
        foreach (var key in git.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            git.Environment.Remove(key);
        var status = await Process.RunAsync(git, token);
        token.ThrowIfCancellationRequested();
        if (status.ExitCode != 0)
            throw new InvalidOperationException("Failed to initialize sample branch.");
    }

    internal async Task<LocalWorkspaceHost> OpenHostAsync(CancellationToken token)
    {
        PrepareFiles();
        return new LocalWorkspaceHost(await CatalogAsync(token));
    }

    internal Task<WorkspaceCatalog> CatalogAsync(CancellationToken token)
    {
        var workspace = new WorkspaceId("main");
        return WorkspaceCatalog.CreateAsync(
            [new(new("alpha"), [new(workspace, First)]), new(new("beta"), [new(workspace, Second)])], History, token);
    }

    // This is the only fixture that intentionally runs a child which exits mid-write.
    internal async Task ExpectCrashAsync(string command, int expectedExit, CancellationToken token)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(WorkspaceFixture).Assembly.Location, command },
            WorkingDirectory = Home,
            CreateNoWindow = true,
            InheritedHandles = []
        };
        using var process = Process.Start(start)!;
        try
        {
            var status = await process.WaitForExitStatusAsync(token);
            Expect(status.ExitCode == expectedExit, $"Unexpected {command} exit {status.ExitCode}.");
        }
        finally
        {
            if (!process.TryWaitForExitStatus(TimeSpan.Zero, out _))
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitStatusAsync();
            }
        }
    }

    private static void Seed(string root, string label)
    {
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        Directory.CreateDirectory(Path.Combine(root, "checks"));
        File.WriteAllText(Path.Combine(root, "tests.list"), "checks/verify.txt\nignored");
        File.WriteAllText(Path.Combine(root, "checks", "verify.txt"), $"test\nAssert.Equal(\"{label}\", actual)");
        File.WriteAllText(Path.Combine(root, "target.txt"), "header\nbase\n");
        File.WriteAllText(Path.Combine(root, "guide.txt"), $"title\n{label}\r\nend");
        File.WriteAllText(Path.Combine(root, "notes.txt"), $"notes {label}");
        File.WriteAllText(Path.Combine(root, ".env"), "PRIVATE");
        File.WriteAllText(Path.Combine(root, "large.txt"), new string('z', 16001));
    }

    public void Dispose()
    {
        // Loose Git objects in a real commit are read-only on Windows.
        var objects = Path.Combine(First, ".git", "objects");
        if (OperatingSystem.IsWindows() && Directory.Exists(objects))
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in Directory.EnumerateFiles(objects, "*", options))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
        }
        _home.Delete(recursive: true);
    }
}
