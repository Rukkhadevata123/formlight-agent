using System.Diagnostics;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using Formlight.Agent.Tools.Local;
using Formlight.Execution;

namespace Formlight.Agent.Cli;

/// <summary>Run one model-driven repository question. The host owns authentication and work sessions.</summary>
public sealed class AskCommand(HttpClient modelHttp)
{
    private const string LocalUsage = "Usage: Formlight.Agent.Cli ask [--root PATH] [--settings PATH] QUESTION";
#if INCLUDE_MINIMCP
    internal const string Usage = LocalUsage +
        "\n       Formlight.Agent.Cli ask --project ID --workspace ID --minimcp-config PATH [--settings PATH] QUESTION";
#else
    internal const string Usage = LocalUsage;
#endif

    /// <summary>Write only the final answer to stdout. Diagnostics go to stderr.</summary>
    public async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (Parse(args) is not { } input)
        {
            error.WriteLine(Usage);
            return 2;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        try
        {
            var settingsPath = Path.GetFullPath(input.Settings);
            var settings = await AskSettings.LoadAsync(settingsPath, token);
            await using var host = await OpenHostAsync(input, settingsPath, settings.ApiKeyFile, token);
            await using var session = await host.OpenAsync(input.Project, input.Workspace, cancellationToken: token);
            var model = await settings.CreateModelAsync(modelHttp, token);
            var agent = new AgentLoop(model, WorkspaceTools.Create(session), settings.MaxRequests);
            error.WriteLine($"Model {settings.Model} | Workspace {input.Project}/{input.Workspace} | Request limit {settings.MaxRequests}");
            var since = Stopwatch.GetTimestamp();
            var turn = await agent.RunAsync(input.Question, token);
            Report(turn, Stopwatch.GetElapsedTime(since), error);
            if (turn.Status == TurnStatus.Completed)
                output.WriteLine(turn.Steps[^1].Text);
            return turn.Status switch
            {
                TurnStatus.Completed => 0,
                TurnStatus.Cancelled when cancellationToken.IsCancellationRequested => 130,
                _ => 1
            };
        }
        catch (OperationCanceledException)
        {
            error.WriteLine(cancellationToken.IsCancellationRequested ? "Cancelled." : "Request timed out.");
            return cancellationToken.IsCancellationRequested ? 130 : 1;
        }
        catch (WorkspaceBusyException)
        {
            error.WriteLine("Workspace busy. Select another worktree or release the current writer first.");
            return 1;
        }
        catch (WorkspaceException)
        {
            error.WriteLine("Cannot open the local workspace. Check the directory, protected paths, Git and Bash.");
            return 1;
        }
        catch (InvalidDataException problem)
        {
            error.WriteLine(problem.Message);
            return 1;
        }
        catch (Exception problem) when (problem is HttpRequestException or IOException
            or UnauthorizedAccessException or JsonException or ArgumentException or FormatException
            or InvalidOperationException or KeyNotFoundException or TimeoutException)
        {
            // Do not echo paths, protocol payloads, configuration text or server error bodies.
            error.WriteLine($"Cannot complete question ({problem.GetType().Name}). Check settings and workspace access.");
            return 1;
        }
    }

    private sealed record Options(string Project, string Workspace, string? Root, string? Service, string Settings, string Question);

    private static Options? Parse(string[] args)
    {
        if (args is not ["ask", .., var question] || string.IsNullOrWhiteSpace(question)
            || question.StartsWith("--", StringComparison.Ordinal))
        {
            return null;
        }
        var settings = AskSettings.DefaultPath;
        var options = args[1..^1];
        if (options is [.., "--settings", var file])
        {
            settings = file;
            options = options[..^2];
        }
        return string.IsNullOrWhiteSpace(settings) ? null : options switch
        {
            [] => new("local", "main", Environment.CurrentDirectory, null, settings, question),
            ["--root", var path] when !string.IsNullOrWhiteSpace(path) =>
                new("local", "main", path, null, settings, question),
#if INCLUDE_MINIMCP
            ["--project", var project, "--workspace", var workspace, "--minimcp-config", var config]
                when !string.IsNullOrWhiteSpace(config) && !string.IsNullOrWhiteSpace(project)
                    && !string.IsNullOrWhiteSpace(workspace) => new(project, workspace, null, config, settings, question),
#endif
            _ => null
        };
    }

    private static async Task<IWorkspaceHost> OpenHostAsync(Options input, string settingsPath, string keyPath,
        CancellationToken token)
    {
#if INCLUDE_MINIMCP
        if (input.Service is { } config)
            return await MiniMcp.MiniMcpClient.ConnectLocalAsync(config, token);
#endif

        var workspace = new WorkspaceDefinition(new(input.Workspace), Path.GetFullPath(input.Root!));
        var history = Path.Combine(Path.GetDirectoryName(settingsPath)!, "recovery");
        var catalog = await WorkspaceCatalog.CreateAsync([new(new(input.Project), [workspace])], history,
            token, [settingsPath, keyPath]);
        return new LocalWorkspaceHost(catalog);
    }

    private static void Report(TurnResult turn, TimeSpan elapsed, TextWriter error)
    {
        foreach (var step in turn.Steps)
        {
            foreach (var (call, result) in step.Exchanges)
            {
                error.WriteLine($"  {call.Name} {result.Status} | {result.Content.Length} chars{Details(result)}");
            }
        }
        var usage = turn.Steps.All(s => s.Usage is not null) && turn.Steps.Length == turn.RequestNumber
            ? $"{turn.Steps.Sum(s => (long)s.Usage!.Input)} in, {turn.Steps.Sum(s => (long)s.Usage!.Output)} out"
            : "unknown";
        error.WriteLine($"Turn {turn.Status} | {turn.RequestNumber} requests | Tokens {usage} | {elapsed.TotalSeconds:F2}s");
        if (turn.Error is not null)
            error.WriteLine(turn.Error);
    }

    private static string Details(ToolResult result)
    {
        if (!result.Content.StartsWith('{'))
            return "";
        var data = JsonElement.Parse(result.Content);
        var info = data.GetProperty("outcome").GetString();
        var body = data.GetProperty("data");
        if (body.ValueKind == JsonValueKind.Object)
        {
            if (body.TryGetProperty("path", out var path))
                info += $" {path.GetRawText()} lines {body.GetProperty("startLine")}-{body.GetProperty("endLine")}";
            if (body.TryGetProperty("exitCode", out var exit))
                info += $" exit={exit}";
            if (body.TryGetProperty("truncated", out var truncated) || body.TryGetProperty("outputTruncated", out truncated))
                info += $" truncated={truncated.GetBoolean()}";
        }
        return $" | {info}";
    }
}
