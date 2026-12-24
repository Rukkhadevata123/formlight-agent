using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ModelChecks
{
    internal static async Task Discovery(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var path = files.Settings;
        var catalog = (await ConfigureAsync(path, token)).Providers;
        var primary = catalog.Choices().Single();
        catalog.ConfigureModel(primary, "small", "", null);
        catalog.ConfigureModel(primary, "manual", "", null);
        var stage = 0;
        var service = new ResponseFixture
        {
            DirectoryPage = query => (stage, query) switch
            {
                (0, "") => """
                    {"data":[{"id":"test","context_window":1048576,"max_output_tokens":393216,
                    "input_modalities":["text","image"],"effort":{"supported_levels":["low","high"]}}],
                    "has_more":true,"last_id":"test"}
                    """,
                (0, "?after=test") => """{"data":[{"id":"small","context_window":32768,"max_output_tokens":4096},{"id":"bare"}]}""",
                (1, _) => throw new HttpRequestException("dummy-fixture"),
                (2, _) => """{"data":[{"id":"bare"}]}""",
                _ => throw new InvalidOperationException("Unexpected page.")
            }
        };
        using var http = new HttpClient(service);
        var listing = await catalog.RefreshAsync(primary, http, token);
        var large = catalog.SelectProvider("fixture", null)!;
        Expect(large is
        {
            MaxInputTokens: 272000, MaxOutputTokens: 128000, Efforts: "low,high",
            Capabilities: { ContextWindow: 1048576, InputModalities: "text,image" }
        } &&
            catalog.SelectProvider("fixture", null, "small") is { MaxInputTokens: 28672, MaxOutputTokens: 4096 } &&
            listing.Models["bare"] == new ModelCapabilities(), "Directory, small window or unknown field mismatch.");
        catalog.ConfigureModel(large, "test", "low,high", "low", settings: new(Budget: new(0, 150000)));
        large = catalog.SelectProvider("fixture", null)!;
        Expect(large.MaxInputTokens == 898576 && large.MaxOutputTokens == 150000, "Maximum window did not reserve output.");
        stage++;
        try
        {
            await catalog.RefreshAsync(large, http, token);
            throw new InvalidOperationException("Accepted a broken refresh.");
        }
        catch (InvalidDataException e)
        {
            Expect(!e.Message.Contains(service.Credential, StringComparison.Ordinal) &&
                new ProviderCatalog(path).CachedDirectory("fixture")?.Models.Count == 3, "Offline cache lost or key leaked.");
        }
        stage++;
        await catalog.RefreshAsync(large, http, token);
        var current = new ProviderCatalog(path);
        var unavailable = current.SelectProvider("fixture", null)!;
        Expect(unavailable.Problem is not null && current.SelectProvider("fixture", null, "manual")?.Problem is null,
            "An unlisted manual model was retired or a removed model was silently replaced.");
        try
        {
            await current.ConnectAsync(unavailable, http, false, token);
            throw new InvalidOperationException("Removed model admitted.");
        }
        catch (InvalidDataException) { }
        Expect(service.Requests.Count == 0, "Discovery submitted a prompt.");
    }

    internal static async Task PresetsAndCosts(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var path = files.Settings;
        var options = await ConfigureAsync(path, token, "--root", files.First);
        var catalog = options.Providers;
        var rates = new TokenRates("USD", 2, 10, 1);
        catalog.ConfigureModel(catalog.Choices().Single(), "test", "low,high", "low",
            settings: new(new(1048576, 128000, "text", true, true), new(64000, 8000), rates));
        var model = catalog.Choices().Single();
        Expect(model.MaxInputTokens == 56000, "Custom window ignored.");
        catalog.SetPreset(model, "审查", new("high", 1048576, 128000, 48));
        var review = new ProviderCatalog(path).SelectProvider("fixture", null, "test", "审查")!;
        Expect(review.MaxInputTokens == 920576 && review.MaxOutputTokens == 128000 && review.RequestLimit(true) == 48 &&
            catalog.SelectProvider(null, review.Label) == review && catalog.SelectProvider(null, null, "test", "unknown") is null,
            "Preset selection did not round-trip.");
        var priced = UsageAnswer(new
        {
            input_tokens = 1000,
            output_tokens = 75,
            total_tokens = 1075,
            input_tokens_details = new { cached_tokens = 300 }
        });
        var reported = UsageAnswer(new
        {
            input_tokens = 500,
            output_tokens = 10,
            total_tokens = 510,
            cost = 0.03m,
            cost_currency = "CNY"
        });
        var service = new ResponseFixture(priced, reported, Answer("Unknown"));
        await using var desk = Open(options, service, token);
        var id = await desk.StartAsync(new("Inspect", "local", review, true, null, null, false));
        await FinishedAsync(desk, id, token);
        var first = desk.Read(id, 1).Single();
        Expect(first.Result is
        {
            Diagnostics: { Limit: 48, Requests: [{ Input.InputLimit: 920576 }] },
            Steps: [{ Usage.Cost: { Total: 0.00245m, Cache: 0.0003m, Reported: false } }]
        },
            $"Unexpected estimated cost: {first.Result.Steps.FirstOrDefault()?.Usage?.Cost}");
        var cliService = new ResponseFixture(priced);
        using var http = new HttpClient(cliService);
        using var trace = new StringWriter();
        var code = await new AskCommand(http).RunAsync(["edit", "--settings", path, "--root", files.First, "--provider",
            "fixture", "--model", "test", "--preset", "审查", "Inspect"], TextWriter.Null, trace, token);
        Expect(code == 0 && trace.ToString().Contains("Request limit 48", StringComparison.Ordinal) &&
            trace.ToString().Contains("USD", StringComparison.Ordinal), $"CLI preset or price lost: {trace}");
        foreach (var body in new[] { cliService.Requests.Single(), service.Requests.Single() })
        {
            Expect(body.GetProperty("model").GetString() == "test" && body.GetProperty("max_output_tokens").GetInt32() == 128000 &&
                body.GetProperty("reasoning").GetProperty("effort").GetString() == "high" &&
                Guidance(body).Contains("of 920576 tokens", StringComparison.Ordinal),
                "Web and CLI must send the effective preset, without its display name.");
        }
        var second = await ContinueAsync(first);
        Expect(second.Result.Steps.Single().Usage?.Cost is { Reported: true, Total: 0.03m }, "Server charge missing.");
        var last = await ContinueAsync(second);
        var sum = CostSummary.Include(last.Result, last.PriorCosts);
        Expect(sum is { Missing: 1, Totals.Length: 2 } && sum.Totals.Any(t => t.Currency == "CNY" && t.Amount == 0.03m) &&
            sum.Totals.Any(t => t.Currency == "USD" && t.Amount == 0.00245m), "Incomplete or mixed-currency report.");
        var withWrites = rates with { CacheWrite = 3 };
        Expect(rates.Estimate(new(2, 3)) is null && rates.Estimate(new(2, 3, 4)) is null &&
            withWrites.Estimate(new(2, 3, 1)) is null && withWrites.Estimate(new(2, 3, 1, 1))?.Cache == 0.000004m &&
            new TokenRates("USD", 2, 3).Estimate(new(2, 3, 1)) is null,
            "Incomplete cache counters or rates counted as free.");
        catalog.SetPreset(review, "审查", null);
        Expect(catalog.SelectProvider(null, review.Label) is null, "Preset removal silently chose another model.");
        foreach (var invalid in new ModelPreset[] { new(Window: 1048577), new(Output: 0), new(Requests: 49), new("bogus") })
        {
            try
            {
                catalog.SetPreset(model, "invalid", invalid);
                throw new InvalidOperationException("Invalid preset was accepted.");
            }
            catch (InvalidDataException) { }
        }
        catalog.ConfigureModel(model, "limited", "", null, settings: new(new(Tools: false)));
        try
        {
            await catalog.ConnectAsync(catalog.SelectProvider("fixture", null, "limited")!, http, false, token);
            throw new InvalidOperationException("Explicit lack of tool support was ignored.");
        }
        catch (InvalidDataException) { }

        async Task<TurnRecord> ContinueAsync(TurnRecord previous)
        {
            await desk.StartAsync(new("Next", "local", review, false, id, previous.TurnId, false));
            await FinishedAsync(desk, id, token);
            return desk.Read(id, 1).Single();
        }
    }

    internal static async Task ConnectivityProbe(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var path = files.Settings;
        var catalog = (await ConfigureAsync(path, token)).Providers;
        var model = catalog.Choices().Single();

        // 1. Full happy path: /models + streaming + echo_probe function call + continuation.
        var happy = new ResponseFixture(
            ToolStream("probe-1", ModelConnectivityProbe.ProbeToolName, """{"token":"probe-ok"}"""),
            Answer("probe-ok"))
        {
            DirectoryPage = _ => """{"data":[{"id":"test"},{"id":"other"}]}"""
        };
        using (var http = new HttpClient(happy))
        {
            var report = await catalog.ProbeAsync(model, http, token);
            Expect(report.Ready && report.Error is null && report.ModelRequests == 2 && report.MaxModelRequests == 2,
                $"Expected full probe success: {report}");
            Expect(report.Directory.State == ProbeCheckState.Confirmed &&
                report.FirstEvent.State == ProbeCheckState.Confirmed &&
                report.FunctionCall.State == ProbeCheckState.Confirmed &&
                report.Continuation.State == ProbeCheckState.Confirmed,
                $"Not all stages confirmed: {report}");
            Expect(report.Usage is { Input: 46, Output: 14 }, $"Usage not accumulated across 2 requests: {report.Usage}");
            Expect(happy.Requests.Count == 2, "Expected exactly 2 model requests.");

            var first = happy.Requests[0];
            var second = happy.Requests[1];
            Expect(!first.GetProperty("store").GetBoolean() && !second.GetProperty("store").GetBoolean(),
                "Probe requests must be stateless.");
            Expect(first.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).SequenceEqual([ModelConnectivityProbe.ProbeToolName]),
                "First probe request exposed unexpected tools.");
            Expect(!second.TryGetProperty("tools", out var secondTools) || secondTools.GetArrayLength() == 0,
                "Second probe request must not expose tools.");
            var secondRaw = second.GetRawText();
            Expect(secondRaw.Contains("probe-1", StringComparison.Ordinal) &&
                secondRaw.Contains("probe-ok", StringComparison.Ordinal) &&
                !first.GetRawText().Contains("AGENTS.md", StringComparison.Ordinal) &&
                !first.GetRawText().Contains("read_file", StringComparison.Ordinal),
                "Continuation lost call_id/output or leaked daily prompts/tools.");
        }

        // 2. Direct text response (no function call) + missing /models (404): unobserved items stay Unconfirmed.
        using (var http = new HttpClient(new ProbeHandler(
            models: _ => new(System.Net.HttpStatusCode.NotFound),
            responses: _ => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(Answer("direct-reply"), System.Text.Encoding.UTF8, "text/event-stream")
            })))
        {
            var report = await catalog.ProbeAsync(model, http, token);
            Expect(report.Ready && report.Error is null && report.ModelRequests == 1 &&
                report.Directory.State == ProbeCheckState.Unconfirmed &&
                report.FirstEvent.State == ProbeCheckState.Confirmed &&
                report.FunctionCall.State == ProbeCheckState.Unconfirmed &&
                report.Continuation.State == ProbeCheckState.Unconfirmed,
                $"Expected unconfirmed function call and directory: {report}");
        }

        // 3. Auth rejection on /models stops before sending model requests.
        var modelHits = 0;
        using (var http = new HttpClient(new ProbeHandler(
            models: _ => new(System.Net.HttpStatusCode.Unauthorized),
            responses: _ => { modelHits++; return new(System.Net.HttpStatusCode.Unauthorized); })))
        {
            var report = await catalog.ProbeAsync(model, http, token);
            Expect(!report.Ready && report.Directory.State == ProbeCheckState.Failed &&
                report.FirstEvent.State == ProbeCheckState.Unconfirmed &&
                report.ModelRequests == 0 && modelHits == 0 &&
                !report.Summary.Contains("dummy-fixture", StringComparison.Ordinal),
                $"Auth rejection on /models did not stop cleanly: {report}");
        }

        // 4. Rejection on /responses (HTTP 403) after /models 200.
        using (var http = new HttpClient(new ProbeHandler(
            models: _ => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"test"}]}""", System.Text.Encoding.UTF8, "application/json")
            },
            responses: _ => new(System.Net.HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"error":{"message":"dummy-fixture forbidden"}}""", System.Text.Encoding.UTF8, "application/json")
            })))
        {
            var report = await catalog.ProbeAsync(model, http, token);
            Expect(!report.Ready && report.Directory.State == ProbeCheckState.Confirmed &&
                report.FirstEvent.State == ProbeCheckState.Failed &&
                report.FunctionCall.State == ProbeCheckState.Unconfirmed &&
                report.Continuation.State == ProbeCheckState.Unconfirmed &&
                report.ModelRequests == 1 &&
                !report.FirstEvent.Detail.Contains("dummy-fixture", StringComparison.Ordinal),
                $"403 rejection not reported cleanly: {report}");
        }

        // 5. Stream drop after first event on Request 1 (missing response.completed).
        var truncatedStream = Event(new { type = "response.output_text.delta", delta = "partial" });
        using (var http = new HttpClient(new ProbeHandler(
            models: _ => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"test"}]}""", System.Text.Encoding.UTF8, "application/json")
            },
            responses: _ => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(truncatedStream, System.Text.Encoding.UTF8, "text/event-stream")
            })))
        {
            var report = await catalog.ProbeAsync(model, http, token);
            Expect(!report.Ready && report.Error is not null &&
                report.FirstEvent.State == ProbeCheckState.Confirmed &&
                report.FunctionCall.State == ProbeCheckState.Unconfirmed &&
                report.Continuation.State == ProbeCheckState.Unconfirmed &&
                report.ModelRequests == 1,
                $"Stream drop on Request 1 was misclassified: {report}");
        }

        // 6. Stream drop on Request 2 after valid function call on Request 1.
        var attempt = 0;
        using (var http = new HttpClient(new ProbeHandler(
            models: _ => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"test"}]}""", System.Text.Encoding.UTF8, "application/json")
            },
            responses: _ => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(++attempt == 1
                    ? ToolStream("probe-2", ModelConnectivityProbe.ProbeToolName, """{"token":"probe-ok"}""")
                    : truncatedStream, System.Text.Encoding.UTF8, "text/event-stream")
            })))
        {
            var report = await catalog.ProbeAsync(model, http, token);
            Expect(!report.Ready && report.Error is not null &&
                report.FirstEvent.State == ProbeCheckState.Confirmed &&
                report.FunctionCall.State == ProbeCheckState.Confirmed &&
                report.Continuation.State == ProbeCheckState.Failed &&
                report.ModelRequests == 2,
                $"Stream drop on Request 2 was misclassified: {report}");
        }

        // 7. Redirect on /responses (HTTP 307) after /models 200.
        using (var http = new HttpClient(new ProbeHandler(
            models: _ => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"test"}]}""", System.Text.Encoding.UTF8, "application/json")
            },
            responses: _ =>
            {
                var redirect = new HttpResponseMessage(System.Net.HttpStatusCode.TemporaryRedirect);
                redirect.Headers.Location = new Uri("https://evil.invalid/v1/responses");
                return redirect;
            })))
        {
            var report = await catalog.ProbeAsync(model, http, token);
            Expect(!report.Ready && report.Directory.State == ProbeCheckState.Confirmed &&
                report.FirstEvent.State == ProbeCheckState.Failed &&
                report.FirstEvent.Detail.Contains("重定向", StringComparison.Ordinal) &&
                report.ModelRequests == 1,
                $"Redirect on /responses was not refused cleanly: {report}");
        }

        // 8. Undeclared function call is rejected before Request 2.
        using (var http = new HttpClient(new ProbeHandler(
            models: _ => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"test"}]}""", System.Text.Encoding.UTF8, "application/json")
            },
            responses: _ => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(ToolStream("bad-call", "bash", """{"command":"id"}"""),
                    System.Text.Encoding.UTF8, "text/event-stream")
            })))
        {
            var report = await catalog.ProbeAsync(model, http, token);
            Expect(!report.Ready && report.FirstEvent.State == ProbeCheckState.Confirmed &&
                report.FunctionCall.State == ProbeCheckState.Failed &&
                report.Continuation.State == ProbeCheckState.Unconfirmed &&
                report.ModelRequests == 1,
                $"Undeclared tool call in probe was not rejected: {report}");
        }
    }

    private sealed class ProbeHandler(Func<HttpRequestMessage, HttpResponseMessage> models,
        Func<HttpRequestMessage, HttpResponseMessage> responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(request.Method == HttpMethod.Get ? models(request) : responses(request));
        }
    }
}
