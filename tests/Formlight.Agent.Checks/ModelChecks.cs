using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using static Formlight.Agent.Checks.DeskFixture;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ModelChecks
{
    internal static async Task Discovery()
    {
        using var files = new WorkspaceFixture();
        var path = Path.Combine(files.Home, "settings.json");
        var catalog = (await ConfigureAsync(path, default)).Providers;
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
        var listing = await catalog.RefreshAsync(primary, http, default);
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
            await catalog.RefreshAsync(large, http, default);
            throw new InvalidOperationException("Accepted a broken refresh.");
        }
        catch (InvalidDataException e)
        {
            Expect(!e.Message.Contains(service.Credential, StringComparison.Ordinal) &&
                new ProviderCatalog(path).CachedDirectory("fixture")?.Models.Count == 3, "Offline cache lost or key leaked.");
        }
        stage++;
        await catalog.RefreshAsync(large, http, default);
        var current = new ProviderCatalog(path);
        var unavailable = current.SelectProvider("fixture", null)!;
        Expect(unavailable.Problem is not null && current.SelectProvider("fixture", null, "manual")?.Problem is null,
            "An unlisted manual model was retired or a removed model was silently replaced.");
        try
        {
            await current.ConnectAsync(unavailable, http, false, default);
            throw new InvalidOperationException("Removed model admitted.");
        }
        catch (InvalidDataException) { }
        Expect(service.Requests.Count == 0, "Discovery submitted a prompt.");
    }

    internal static async Task PresetsAndCosts()
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var path = Path.Combine(files.Home, "settings.json");
        var options = await ConfigureAsync(path, default, "--root", files.First);
        var catalog = options.Providers;
        var rates = new TokenRates("USD", 2, 10, 1);
        catalog.ConfigureModel(catalog.Choices().Single(), "test", "low,high", "low",
            settings: new(new(1048576, 128000, "text", true, true), new(64000, 8000), rates));
        var model = catalog.Choices().Single();
        Expect(model.MaxInputTokens == 56000, "Custom window ignored.");
        catalog.SetPreset(model, "审查", new("high", 1048576, 128000, 11));
        var review = new ProviderCatalog(path).SelectProvider("fixture", null, "test", "审查")!;
        Expect(review.MaxInputTokens == 920576 && review.MaxOutputTokens == 128000 && review.RequestLimit(true) == 11 &&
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
        await using var desk = Open(options, service);
        var id = await desk.StartAsync(new("Inspect", "local", review, true, null, null, false));
        await FinishedAsync(desk, id, default);
        var first = desk.Read(id, 1).Single();
        Expect(first.Result is
        {
            Diagnostics: { Limit: 11, Requests: [{ Input.InputLimit: 920576 }] },
            Steps: [{ Usage.Cost: { Total: 0.00245m, Cache: 0.0003m, Reported: false } }]
        },
            $"Unexpected estimated cost: {first.Result.Steps.FirstOrDefault()?.Usage?.Cost}");
        var cliService = new ResponseFixture(priced);
        using var http = new HttpClient(cliService);
        using var trace = new StringWriter();
        var code = await new AskCommand(http).RunAsync(["edit", "--settings", path, "--root", files.First, "--provider",
            "fixture", "--model", "test", "--preset", "审查", "Inspect"], TextWriter.Null, trace, default);
        Expect(code == 0 && trace.ToString().Contains("Request limit 11", StringComparison.Ordinal) &&
            trace.ToString().Contains("USD", StringComparison.Ordinal), $"CLI preset or price lost: {trace}");
        foreach (var body in new[] { cliService.Requests.Single(), service.Requests.Single() })
        {
            Expect(body.GetProperty("model").GetString() == "test" && body.GetProperty("max_output_tokens").GetInt32() == 128000 &&
                body.GetProperty("reasoning").GetProperty("effort").GetString() == "high" &&
                body.GetProperty("instructions").GetString()!.Contains("of 920576 tokens", StringComparison.Ordinal),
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
        foreach (var invalid in new ModelPreset[] { new(Window: 1048577), new(Output: 0), new(Requests: 33), new("bogus") })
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
            await catalog.ConnectAsync(catalog.SelectProvider("fixture", null, "limited")!, http, false, default);
            throw new InvalidOperationException("Explicit lack of tool support was ignored.");
        }
        catch (InvalidDataException) { }

        async Task<TurnRecord> ContinueAsync(TurnRecord previous)
        {
            await desk.StartAsync(new("Next", "local", review, false, id, previous.TurnId, false));
            await FinishedAsync(desk, id, default);
            return desk.Read(id, 1).Single();
        }
    }

    private static string UsageAnswer(object usage)
    {
        var message = new
        {
            type = "message",
            id = "reply",
            role = "assistant",
            content = new[] { new { type = "output_text", text = "OK", annotations = Array.Empty<object>() } }
        };
        return Event(new { type = "response.output_text.delta", delta = "OK" }) + Event(new
        {
            type = "response.completed",
            response = new { status = "completed", output = new[] { message }, usage }
        });
    }
}
