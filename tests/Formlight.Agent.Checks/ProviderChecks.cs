using Formlight.Agent.Cli;
using Formlight.Agent.Models;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ProviderChecks
{
    internal static async Task SharedCatalog(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var path = files.Settings;
        var catalog = new ProviderCatalog(path);
        var stale = new ProviderCatalog(path);
        catalog.Save("first", "https://provider.invalid/api", "one", "first-secret", false, true);
        catalog.Save("second", "https://api.openai.com/v1", "two", "other-secret", false, true);
        var other = catalog.Choices().Single(p => p.Id == "second");
        Expect(other is { MaxInputTokens: 272_000, MaxOutputTokens: 128_000, MaxRequests: 24, MaxEditRequests: null }
            && other.RequestLimit(true) == 24, "Wrong default budget.");
        foreach (var (input, output) in new[] { (0, 1), (1, 0), (1, 128_001), (272_001, 128_000), (int.MaxValue, 1) })
        {
            try
            {
                catalog.SetLimits(other, input, output, other.Timeouts, other.MaxRequests, other.MaxEditRequests);
                throw new InvalidOperationException("Invalid provider budget was accepted.");
            }
            catch (InvalidDataException) { }
        }
        foreach (var (general, edit) in new[] { (1, 6), (49, 6), (6, 1), (6, 49) })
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
            catalog.SetLimits(other, 180_000, 32_000, new(1200, 420, 90), 9, 48);
        var saved = new ProviderCatalog(path).Choices().Single(p => p.Id == "second");
        Expect(saved.Timeouts == new Core.TimeLimits(1200, 420, 90) &&
            saved.RequestLimit(false) == 9 && saved.RequestLimit(true) == 48, "Per-provider limits were not saved.");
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
                output, trace, token);
            Expect(exit == 0 && stub.Requests.Count == 2, $"Model failed: {trace}");
            Expect(trace.ToString().Contains($"Request limit {(second ? 9 : 24)}", StringComparison.Ordinal),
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
            Expect(await cli.RunAsync(["providers", "--settings", path], output, trace, token) == 0 &&
                !output.ToString().Contains("-secret", StringComparison.Ordinal), "CLI exposed credentials.");
        }
        var history = new Core.ConversationStore(Path.Combine(files.Home, "conversations"));
        var resume = history.Latest().Single(t => t.Model!.StartsWith("first ·", StringComparison.Ordinal));
        using (var http = new HttpClient(new ResponseFixture(Answer("Still first.")) { Credential = "first-secret" }))
        {
            var exit = await new AskCommand(http).RunAsync(["ask", "--root", files.First, "--settings", path,
                "--resume", resume.ConversationId.ToString(), "Continue"], TextWriter.Null, TextWriter.Null, token);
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

    internal static async Task LoopbackEndpoints(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var path = files.Settings;
        var catalog = new ProviderCatalog(path);

        string[] rejected =
        [
            "http://api.openai.com/v1",
            "http://api.deepseek.com/v1",
            "http://192.168.1.10:11434/v1",
            "http://10.0.0.5:11434/v1",
            "http://0.0.0.0:11434/v1",
            "http://localhost.evil.com:11434/v1",
            "http://sub.localhost:11434/v1",
            "http://localhost.:11434/v1",
            "http://127.0.0.1.nip.io:11434/v1",
            "http://evil-localhost:11434/v1",
            "http://127.0.0.2:11434/v1",
            "http://127.1:11434/v1",
            "http://0177.0.0.1:11434/v1",
            "http://2130706433/v1",
            "http://[::ffff:127.0.0.1]:11434/v1",
            "http://user:pass@127.0.0.1:11434/v1",
            "https://user@api.openai.com/v1",
            "http://127.0.0.1:11434/v1?x=1",
            "http://127.0.0.1:11434/v1#frag",
            @"http://127.0.0.1:11434\@evil.com/v1",
            "ftp://127.0.0.1:11434/v1",
            "file:///tmp/models"
        ];
        foreach (var bad in rejected)
        {
            Reject(() => catalog.Save("bad", bad, "demo", "local-key", false, true));
            if (Uri.TryCreate(bad, UriKind.Absolute, out var uri))
            {
                Expect(!ModelEndpoint.IsAllowed(uri), $"ModelEndpoint accepted forbidden URL: {bad}");
                using var http = new HttpClient(new ResponseFixture());
                try
                {
                    _ = new ResponsesModelClient(http, uri, "local-key", "demo");
                    throw new InvalidOperationException($"ResponsesModelClient accepted forbidden URL: {bad}");
                }
                catch (ArgumentException) { }
            }
        }

        Expect(!DeepSeekWebClient.Supports("http://127.0.0.1:11434/v1") &&
            !DeepSeekWebClient.Supports("http://localhost:11434/v1") &&
            !DeepSeekWebClient.Supports("http://api.deepseek.com/v1") &&
            DeepSeekWebClient.Supports("https://api.deepseek.com/v1"),
            "Loopback HTTP weakened DeepSeek official web endpoint restrictions.");

        var placeholder = ModelEndpoint.CreateLocalPlaceholderKey();
        Expect(placeholder.StartsWith("formlight-local-", StringComparison.Ordinal) && placeholder.Length >= 24 &&
            placeholder != ModelEndpoint.CreateLocalPlaceholderKey(), "Placeholder key must be unique and non-empty.");

        catalog.Save("local-v4", "http://127.0.0.1:11434/v1/", "llama", placeholder, false, true);
        catalog.Save("local-v6", "http://[::1]:11434/v1", "llama", ModelEndpoint.CreateLocalPlaceholderKey(), false, true);
        catalog.Save("local-host", "http://LOCALHOST:11434/v1", "llama", ModelEndpoint.CreateLocalPlaceholderKey(), false, true);
        catalog.Save("cloud", "https://api.openai.com/v1", "gpt", "cloud-secret", false, true);

        var reloaded = new ProviderCatalog(path).Choices();
        Expect(reloaded.Single(p => p.Id == "local-v4").Label == "local-v4 · llama · http://127.0.0.1:11434/v1",
            "IPv4 loopback label was corrupted.");
        Expect(reloaded.Single(p => p.Id == "local-v6").Label == "local-v6 · llama · http://[::1]:11434/v1",
            "IPv6 loopback label was corrupted.");
        Expect(reloaded.Single(p => p.Id == "local-host").Label == "local-host · llama · http://localhost:11434/v1",
            "localhost label was corrupted.");
        Expect(reloaded.Single(p => p.Id == "cloud").Label == "cloud · gpt · api.openai.com/v1",
            "HTTPS label changed unexpectedly.");
        Expect(!File.ReadAllText(path).Contains(placeholder, StringComparison.Ordinal),
            "Placeholder credential leaked in plain settings.json.");

        // Verify real loopback HTTP transport (127.0.0.1, localhost, and ::1 when available),
        // proxy bypass, redirect refusal, and rejection of poisoned localhost resolution.
        await VerifyLiveLoopbackTransportAsync(files, token);
    }

    private static async Task VerifyLiveLoopbackTransportAsync(WorkspaceFixture files, CancellationToken token)
    {
        var secret = ModelEndpoint.CreateLocalPlaceholderKey();
        var redirectTargetHits = 0;
        var proxyHits = 0;
        var mode = "ok";

        using var target = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        target.Start();
        var targetPort = ((System.Net.IPEndPoint)target.LocalEndpoint).Port;
        using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        var port = ((System.Net.IPEndPoint)server.LocalEndpoint).Port;
        using var proxy = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        proxy.Start();
        var proxyPort = ((System.Net.IPEndPoint)proxy.LocalEndpoint).Port;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var targetLoop = ServeLoopAsync(target, _ =>
        {
            Interlocked.Increment(ref redirectTargetHits);
            return ("200 OK", "application/json", """{"data":[]}""");
        }, stop.Token);
        var proxyLoop = ServeLoopAsync(proxy, _ =>
        {
            Interlocked.Increment(ref proxyHits);
            return ("502 Bad Gateway", "text/plain", "proxy-should-be-bypassed");
        }, stop.Token);
        var modelLoop = ServeLoopAsync(server, requestLine =>
        {
            if (mode == "redirect")
                return ("302 Found", "text/plain", "", $"Location: http://127.0.0.1:{targetPort}/v1/models\r\n");
            if (requestLine.StartsWith("GET /v1/models", StringComparison.Ordinal))
                return ("200 OK", "application/json", """{"data":[{"id":"local-model"}]}""", "");
            return ("200 OK", "text/event-stream", Answer("local-http-ok"), "");
        }, stop.Token);

        var oldHttpProxy = Environment.GetEnvironmentVariable("HTTP_PROXY");
        try
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", $"http://127.0.0.1:{proxyPort}");
            using var transport = ModelEndpoint.CreateTransport();
            using var http = new HttpClient(transport) { Timeout = TimeSpan.FromSeconds(15) };

            foreach (var host in new[] { $"http://127.0.0.1:{port}/v1", $"http://localhost:{port}/v1" })
            {
                var settingsPath = Path.Combine(files.Home, $"loopback-{Guid.NewGuid():N}.json");
                var localCatalog = new ProviderCatalog(settingsPath);
                localCatalog.Save("local", host, "local-model", secret, false, true);
                var choice = localCatalog.Choices().Single();
                var listing = await localCatalog.RefreshAsync(choice, http, token);
                Expect(listing.Models.ContainsKey("local-model"), $"Loopback /models failed for {host}.");

                using var output = new StringWriter();
                using var error = new StringWriter();
                var exit = await new AskCommand(http).RunAsync(
                    ["ask", "--root", files.First, "--settings", settingsPath, "Ping local model."],
                    output, error, token);
                Expect(exit == 0 && output.ToString().Trim() == "local-http-ok",
                    $"CLI loopback ask failed for {host}: exit={exit} err={error}");
            }
            Expect(proxyHits == 0, "Loopback HTTP traffic leaked through HTTP_PROXY.");

            // Test real IPv6 [::1] loopback if IPv6 loopback is supported on this host.
            System.Net.Sockets.TcpListener? ipv6 = null;
            try
            {
                ipv6 = new System.Net.Sockets.TcpListener(System.Net.IPAddress.IPv6Loopback, 0);
                ipv6.Start();
            }
            catch (System.Net.Sockets.SocketException)
            {
                ipv6?.Dispose();
                ipv6 = null;
            }
            if (ipv6 is not null)
            {
                using (ipv6)
                {
                    var v6Port = ((System.Net.IPEndPoint)ipv6.LocalEndpoint).Port;
                    var v6Loop = ServeLoopAsync(ipv6, line => line.StartsWith("GET /v1/models", StringComparison.Ordinal)
                        ? ("200 OK", "application/json", """{"data":[{"id":"v6-model"}]}""")
                        : ("200 OK", "text/event-stream", Answer("ipv6-ok")), stop.Token);
                    var v6Settings = Path.Combine(files.Home, "loopback-v6.json");
                    var v6Catalog = new ProviderCatalog(v6Settings);
                    v6Catalog.Save("local6", $"http://[::1]:{v6Port}/v1", "v6-model", secret, false, true);
                    var v6Choice = v6Catalog.Choices().Single();
                    var v6Listing = await v6Catalog.RefreshAsync(v6Choice, http, token);
                    Expect(v6Listing.Models.ContainsKey("v6-model"), "IPv6 loopback /models failed.");
                    using var v6Out = new StringWriter();
                    using var v6Err = new StringWriter();
                    var v6Exit = await new AskCommand(http).RunAsync(
                        ["ask", "--root", files.First, "--settings", v6Settings, "Ping IPv6."], v6Out, v6Err, token);
                    Expect(v6Exit == 0 && v6Out.ToString().Trim() == "ipv6-ok", $"IPv6 loopback ask failed: {v6Err}");
                }
            }

            // Verify redirect refusal on both /models and /responses with zero hits to redirect target.
            mode = "redirect";
            var redirectSettings = Path.Combine(files.Home, "redirect.json");
            var redirectCatalog = new ProviderCatalog(redirectSettings);
            redirectCatalog.Save("redir", $"http://127.0.0.1:{port}/v1", "local-model", secret, false, true);
            var redirChoice = redirectCatalog.Choices().Single();
            try
            {
                await redirectCatalog.RefreshAsync(redirChoice, http, token);
                throw new InvalidOperationException("ModelDiscovery followed or accepted a 302 redirect.");
            }
            catch (InvalidDataException e)
            {
                Expect(e.Message.Contains("重定向", StringComparison.Ordinal), $"Unexpected redirect error: {e.Message}");
            }
            var probeReport = await redirectCatalog.ProbeAsync(redirChoice, http, token);
            Expect(!probeReport.Ready && probeReport.Directory.State == ProbeCheckState.Failed &&
                probeReport.Directory.Detail.Contains("重定向", StringComparison.Ordinal) &&
                probeReport.ModelRequests == 0, "Probe did not refuse /models redirect.");
            using var redirErr = new StringWriter();
            var redirExit = await new AskCommand(http).RunAsync(
                ["ask", "--root", files.First, "--settings", redirectSettings, "Redirect test."],
                TextWriter.Null, redirErr, token);
            Expect(redirExit == 1 && redirectTargetHits == 0,
                $"Redirect target received {redirectTargetHits} request(s) or ask succeeded.");

            // Verify poisoned localhost resolution (e.g. non-loopback hosts entry) is refused before connecting.
            using var poisonedTransport = ModelEndpoint.CreateTransport((_, _) =>
                ValueTask.FromResult(new[] { System.Net.IPAddress.Parse("192.168.1.99") }));
            using var poisonedHttp = new HttpClient(poisonedTransport);
            try
            {
                await poisonedHttp.GetAsync($"http://localhost:{port}/v1/models", token);
                throw new InvalidOperationException("Poisoned localhost resolution was allowed.");
            }
            catch (HttpRequestException) { }

            // Verify non-loopback plaintext HTTP is rejected at the transport layer as defense-in-depth.
            try
            {
                await http.GetAsync("http://192.168.1.99:11434/v1/models", token);
                throw new InvalidOperationException("Non-loopback plaintext HTTP passed the transport.");
            }
            catch (HttpRequestException) { }
        }
        finally
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", oldHttpProxy);
            await stop.CancelAsync();
            server.Stop();
            target.Stop();
            proxy.Stop();
            await Task.WhenAll(IgnoreCancel(targetLoop), IgnoreCancel(proxyLoop), IgnoreCancel(modelLoop));
        }
    }

    private static async Task ServeLoopAsync(System.Net.Sockets.TcpListener listener,
        Func<string, (string Status, string ContentType, string Body, string ExtraHeaders)> respond,
        CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            await using var stream = client.GetStream();
            var buffer = new byte[8192];
            var total = 0;
            var headerEnd = -1;
            while (headerEnd < 0 && total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), token);
                if (read == 0)
                    break;
                total += read;
                headerEnd = System.Text.Encoding.ASCII.GetString(buffer, 0, total).IndexOf("\r\n\r\n", StringComparison.Ordinal);
            }
            if (headerEnd < 0)
                continue;
            var headerText = System.Text.Encoding.ASCII.GetString(buffer, 0, headerEnd);
            var requestLine = headerText.Split("\r\n", 2)[0];
            var contentLength = 0;
            foreach (var line in headerText.Split("\r\n").Skip(1))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line["Content-Length:".Length..].Trim(), out var parsed))
                {
                    contentLength = parsed;
                }
            }
            var bodyRead = total - (headerEnd + 4);
            while (bodyRead < contentLength)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, contentLength - bodyRead)), token);
                if (read == 0)
                    break;
                bodyRead += read;
            }
            var (status, contentType, body, extraHeaders) = respond(requestLine);
            var bodyBytes = System.Text.Encoding.UTF8.GetBytes(body);
            var response = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n{extraHeaders}\r\n";
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(response), token);
            await stream.WriteAsync(bodyBytes, token);
            await stream.FlushAsync(token);
        }
    }

    private static Task ServeLoopAsync(System.Net.Sockets.TcpListener listener,
        Func<string, (string Status, string ContentType, string Body)> respond, CancellationToken token)
    {
        return ServeLoopAsync(listener, line =>
        {
            var (status, contentType, body) = respond(line);
            return (status, contentType, body, "");
        }, token);
    }

    private static async Task IgnoreCancel(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (System.Net.Sockets.SocketException) { }
        catch (ObjectDisposedException) { }
    }
}
