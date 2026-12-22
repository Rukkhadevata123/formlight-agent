using System.Diagnostics;
using Formlight.Execution;

namespace Formlight.Agent.Checks;

// Use identical files in independent roots for the in-process and server adapters.
internal sealed class WorkspaceFixture : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("formlight-agent-");
    internal string Home => _home.FullName;
    internal string First => Path.Combine(Home, "工作区甲");
    internal string Second => Path.Combine(Home, "工作区乙");
    internal string History => Path.Combine(Home, "history");

    internal async Task PrepareAsync(CancellationToken token)
    {
        Seed(First, "甲");
        Seed(Second, "乙");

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

    internal Task<WorkspaceCatalog> CatalogAsync(CancellationToken token)
    {
        var workspace = new WorkspaceId("main");
        return WorkspaceCatalog.CreateAsync(
            [new(new("alpha"), [new(workspace, First)]), new(new("beta"), [new(workspace, Second)])], History, token);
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
        _home.Delete(recursive: true);
    }
}
