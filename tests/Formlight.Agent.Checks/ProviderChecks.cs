using Formlight.Agent.Cli;
using Formlight.Agent.Models;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ProviderChecks
{
    internal static async Task SharedCatalog()
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var path = Path.Combine(files.Home, "settings.json");
        var catalog = new ProviderCatalog(path);
        var stale = new ProviderCatalog(path);
        catalog.Save("first", "https://provider.invalid/api", "one", "first-secret", false, true);
        catalog.Save("second", "https://api.openai.com/v1", "two", "other-secret", false, true);
        var other = catalog.Choices().Single(p => p.Id == "second");
        Expect(other is { MaxInputTokens: 272_000, MaxOutputTokens: 128_000, MaxRequests: 6, MaxEditRequests: null }
            && other.RequestLimit(true) == 6, "Wrong default budget.");
        foreach (var (input, output) in new[] { (0, 1), (1, 0), (1, 128_001), (272_001, 128_000), (int.MaxValue, 1) })
        {
            try
            {
                catalog.SetLimits(other, input, output, other.Timeouts, other.MaxRequests, other.MaxEditRequests);
                throw new InvalidOperationException("Invalid provider budget was accepted.");
            }
            catch (InvalidDataException) { }
        }
        foreach (var (general, edit) in new[] { (1, 6), (33, 6), (6, 1), (6, 33) })
        {
            try
            {
                catalog.SetLimits(other, other.MaxInputTokens, other.MaxOutputTokens, other.Timeouts, general, edit);
                throw new InvalidOperationException("Invalid request count was accepted.");
            }
            catch (InvalidDataException) { }
        }
        // A CLI listing may still be reading the previous version while a Web tab saves new limits.
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            catalog.SetLimits(other, 180_000, 32_000, new(1200, 420, 90), 9, 32);
        var saved = new ProviderCatalog(path).Choices().Single(p => p.Id == "second");
        Expect(saved.Timeouts == new Core.TimeLimits(1200, 420, 90) &&
            saved.RequestLimit(false) == 9 && saved.RequestLimit(true) == 32, "Per-provider limits were not saved.");
        other = catalog.Choices().Single(p => p.Id == "second");
        catalog.Update(other, false);
        catalog.Save("second", other.Address, other.Model, "new-secret", true, true);
        try
        {
            stale.Save("stale", other.Address, other.Model, "stale-secret", false, true);
            throw new InvalidOperationException("Overwrote another host's settings.");
        }
        catch (InvalidDataException) { }
        Expect(!File.ReadAllText(path).Contains("-secret", StringComparison.Ordinal), "Raw API key in registry.");
        var call = Function("lookup", "read_file", """{"path":"guide.txt"}""");
        File.WriteAllText(Path.Combine(files.First, "guide.txt"), "guide");
        var reasoning = new
        {
            type = "reasoning",
            id = "rs_test",
            summary = Array.Empty<object>(),
            encrypted_content = "opaque-provider-only"
        };
        foreach (var second in new[] { true, false })
        {
            var stream = Start(1, "lookup") + Finish(1, call) + Completed(reasoning, call);
            var stub = new ResponseFixture(stream, Answer("Answer."))
            {
                Credential = second ? "new-secret" : "first-secret",
                Endpoint = new(second ? "https://api.openai.com/v1/responses" : "https://provider.invalid/api/responses")
            };
            using var http = new HttpClient(stub);
            using var output = new StringWriter();
            using var trace = new StringWriter();
            var cli = new AskCommand(http);
            string[] select = second ? [] : ["--provider", "first"];
            var exit = await cli.RunAsync(["ask", "--root", files.First, "--settings", path, .. select, "Read guide"],
                output, trace, CancellationToken.None);
            Expect(exit == 0 && stub.Requests.Count == 2, $"Model failed: {trace}");
            Expect(trace.ToString().Contains($"Request limit {(second ? 9 : 6)}", StringComparison.Ordinal),
                "Ask must use the general request budget even after credential rotation.");
            var body = stub.Requests[1];
            var input = body.GetProperty("input");
            Expect(body.GetProperty("max_output_tokens").GetInt32() == (second ? 32_000 : 128_000) &&
                !body.TryGetProperty("max_input_tokens", out _), "Wrong provider token settings on the wire.");
            Expect(body.GetProperty("model").GetString() == (second ? "two" : "one") &&
                input[1].GetProperty("encrypted_content").GetString() == "opaque-provider-only" &&
                input[3].GetProperty("call_id").GetString() == "lookup" &&
                input[3].GetProperty("output").GetString()!.Contains("guide", StringComparison.Ordinal),
                "Lost the selected provider, opaque continuation or tool result.");
            Expect(await cli.RunAsync(["providers", "--settings", path], output, trace, CancellationToken.None) == 0 &&
                !output.ToString().Contains("-secret", StringComparison.Ordinal), "CLI exposed credentials.");
        }
        var history = new Core.ConversationStore(Path.Combine(files.Home, "conversations"));
        var resume = history.Latest().Single(t => t.Model!.StartsWith("first ·", StringComparison.Ordinal));
        using (var http = new HttpClient(new ResponseFixture(Answer("Still first.")) { Credential = "first-secret" }))
        {
            var exit = await new AskCommand(http).RunAsync(["ask", "--root", files.First, "--settings", path,
                "--resume", resume.ConversationId.ToString(), "Continue"], TextWriter.Null, TextWriter.Null, CancellationToken.None);
            Expect(exit == 0 && history.Recent(resume.ConversationId).First().Model == resume.Model,
                "Resume silently switched to a different provider.");
        }
        foreach (var record in Directory.EnumerateFiles(Path.Combine(files.Home, "conversations"), "*.json", SearchOption.AllDirectories))
        {
            var json = File.ReadAllText(record);
            Expect(!json.Contains("opaque-provider-only", StringComparison.Ordinal) && !json.Contains("-secret", StringComparison.Ordinal),
                "Leaked private state to history.");
        }
        var first = catalog.Choices().Single(p => p.Id == "first");
        catalog.Update(first, true);
        Expect(new ProviderCatalog(path).Choices() is [{ Id: "second", IsDefault: true, MaxInputTokens: 180_000, MaxOutputTokens: 32_000 }], "Provider removal did not persist.");
    }
}
