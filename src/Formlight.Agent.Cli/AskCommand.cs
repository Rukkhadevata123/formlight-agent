using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using ModelContextProtocol;

namespace Formlight.Agent.Cli;

/// <summary>Run one model-driven repository question. The host owns authentication and work sessions.</summary>
public sealed class AskCommand(HttpClient modelHttp)
{
    internal const string Usage = "Usage: Formlight.Agent.Cli ask --project ID --workspace ID --minimcp-config PATH [--settings PATH] QUESTION";

    /// <summary>Write only the final answer to stdout. Diagnostics go to stderr.</summary>
    public async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (args is not ["ask", "--project", var project, "--workspace", var workspace, "--minimcp-config", var mcpConfig, .. var rest]
            || rest is not ([_] or ["--settings", _, _]) || string.IsNullOrWhiteSpace(rest[^1]))
        {
            error.WriteLine(Usage);
            return 2;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        try
        {
            var file = rest.Length == 3 ? rest[1] : AskSettings.DefaultPath;
            var settings = await AskSettings.LoadAsync(file, token);
            var model = await settings.CreateModelAsync(modelHttp, token);
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            var endpoint = await ConfigureLocalAsync(http, mcpConfig, token);
            await using var client = await MiniMcpClient.ConnectAsync(endpoint, http, token);
            await using var session = await client.OpenAsync(project, workspace, cancellationToken: token);
            var agent = new AgentLoop(model, WorkspaceTools.Create(session), settings.MaxRequests);
            error.WriteLine($"Model {settings.Model} | Workspace {project}/{workspace} | Request limit {settings.MaxRequests}");
            var since = Stopwatch.GetTimestamp();
            var turn = await agent.RunAsync(rest[^1], token);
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
        catch (InvalidDataException problem)
        {
            error.WriteLine(problem.Message);
            return 1;
        }
        catch (Exception problem) when (problem is HttpRequestException or McpException or IOException
            or UnauthorizedAccessException or JsonException or ArgumentException or FormatException
            or InvalidOperationException or KeyNotFoundException or TimeoutException)
        {
            // Do not echo paths, protocol payloads, configuration text or server error bodies.
            error.WriteLine($"Cannot complete question ({problem.GetType().Name}). Check settings and MiniMcp Local access.");
            return 1;
        }
    }

    private static async Task<Uri> ConfigureLocalAsync(HttpClient http, string path, CancellationToken token)
    {
        var config = Path.GetFullPath(path);
        var root = JsonElement.Parse(await File.ReadAllTextAsync(config, token));
        if (root.GetProperty("authentication").GetProperty("mode").GetString() != "Local")
            throw new InvalidDataException("This command requires a separate MiniMcp Local listener.");
        var port = root.GetProperty("port").GetInt32();
        var credential = Path.Combine(Path.GetDirectoryName(config)!, "local-mcp-token");
        var bearer = (await File.ReadAllTextAsync(credential, token)).Trim();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return new Uri($"http://127.0.0.1:{port}/mcp");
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
