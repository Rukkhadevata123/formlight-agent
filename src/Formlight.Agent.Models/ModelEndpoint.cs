using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Formlight.Agent.Models;

/// <summary>Shared validation, formatting and loopback-safe HTTP transport for model endpoints.</summary>
public static class ModelEndpoint
{
    private const string InvalidEndpointMessage =
        "请填写 HTTPS API 基址，或本机回环 HTTP 基址（127.0.0.1、[::1]、localhost），不含用户名、查询参数或片段。";

    /// <summary>Allow HTTPS anywhere and plaintext HTTP only on literal local loopback hosts.</summary>
    public static bool IsAllowed(Uri? endpoint)
    {
        return endpoint is { IsAbsoluteUri: true, UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 } &&
            endpoint.Host.Length != 0 && !endpoint.OriginalString.Contains('\\') &&
            !endpoint.OriginalString.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) &&
            (endpoint.Scheme == Uri.UriSchemeHttps || (endpoint.Scheme == Uri.UriSchemeHttp && IsLoopback(endpoint)));
    }

    /// <summary>True only for literal 127.0.0.1, [::1], or localhost without obfuscated forms or lookalike domains.</summary>
    public static bool IsLoopback(Uri? endpoint)
    {
        return endpoint is { IsAbsoluteUri: true } && TryExtractOriginalHost(endpoint.OriginalString, out var rawHost) &&
            endpoint.HostNameType switch
            {
                UriHostNameType.IPv4 => endpoint.Host == "127.0.0.1" && rawHost == "127.0.0.1",
                UriHostNameType.IPv6 => endpoint.Host == "[::1]" && rawHost == "[::1]",
                UriHostNameType.Dns => string.Equals(endpoint.Host, "localhost", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(rawHost, "localhost", StringComparison.OrdinalIgnoreCase),
                _ => false
            };
    }

    /// <summary>True when the trimmed address parses as an allowed plaintext loopback HTTP endpoint.</summary>
    public static bool IsLoopbackHttp(string? address)
    {
        return !string.IsNullOrWhiteSpace(address) &&
            Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttp && IsAllowed(uri);
    }

    /// <summary>Validate a configured endpoint URI or throw with a user-facing explanation.</summary>
    public static Uri RequireValid(Uri endpoint)
    {
        return IsAllowed(endpoint) ? endpoint : throw new InvalidDataException(InvalidEndpointMessage);
    }

    /// <summary>Parse and validate a user-entered endpoint string.</summary>
    public static Uri Parse(string address)
    {
        var trimmed = address.Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var endpoint) && IsAllowed(endpoint)
            ? endpoint : throw new InvalidDataException(InvalidEndpointMessage);
    }

    /// <summary>Format the address portion of a provider label without slicing fixed scheme lengths.</summary>
    public static string FormatLabelAddress(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
            return address.TrimEnd('/');
        var display = uri.Scheme == Uri.UriSchemeHttps
            ? $"{uri.Authority}{uri.AbsolutePath}"
            : $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}";
        return display.TrimEnd('/');
    }

    /// <summary>Format the authority shown in model pickers, preserving the http:// indicator for loopback endpoints.</summary>
    public static string FormatAuthority(string address)
    {
        return !Uri.TryCreate(address, UriKind.Absolute, out var uri) ? address
            : uri.Scheme == Uri.UriSchemeHttps ? uri.Authority : $"{uri.Scheme}://{uri.Authority}";
    }

    /// <summary>Generate an independent placeholder credential for unauthenticated local loopback services.</summary>
    public static string CreateLocalPlaceholderKey()
    {
        return "formlight-local-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    }

    /// <summary>Create an HTTP handler that disables redirects, bypasses proxies on loopback HTTP, and pins loopback sockets to loopback IPs.</summary>
    public static HttpMessageHandler CreateTransport()
    {
        return new ModelHttpHandler(null);
    }

    /// <summary>Create a transport with a custom resolver for testing localhost resolution boundaries.</summary>
    public static HttpMessageHandler CreateTransport(Func<string, CancellationToken, ValueTask<IPAddress[]>> resolveLoopback)
    {
        ArgumentNullException.ThrowIfNull(resolveLoopback);
        return new ModelHttpHandler(resolveLoopback);
    }

    internal static PipelinePolicy RejectRedirects { get; } = new RejectRedirectPolicy();

    // System.ClientModel treats 3xx responses as non-errors; stop before SSE parsing reads a redirect body.
    private sealed class RejectRedirectPolicy : PipelinePolicy
    {
        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            ProcessNext(message, pipeline, currentIndex);
            EnsureNotRedirect(message.Response);
        }

        public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
            EnsureNotRedirect(message.Response);
        }

        private static void EnsureNotRedirect(PipelineResponse? response)
        {
            if (response is { Status: >= 300 and <= 399 })
                throw new ClientResultException($"Redirect rejected (HTTP {response.Status}).", response);
        }
    }

    private static bool TryExtractOriginalHost(string original, out string host)
    {
        host = "";
        var schemeEnd = original.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
            return false;
        var start = schemeEnd + 3;
        var end = original.IndexOfAny(['/', '?', '#', '\\'], start);
        var authority = end < 0 ? original[start..] : original[start..end];
        if (authority.Length == 0 || authority.Contains('@'))
            return false;
        if (authority[0] == '[')
        {
            var close = authority.IndexOf(']');
            if (close < 0 || (close + 1 < authority.Length && authority[close + 1] != ':'))
                return false;
            host = authority[..(close + 1)];
            return true;
        }
        var colon = authority.IndexOf(':');
        host = colon < 0 ? authority : authority[..colon];
        return host.Length > 0;
    }

    // Separate HTTPS and loopback HTTP pools so loopback traffic never inherits proxy settings
    // and never connects to a non-loopback IP address if localhost resolution is altered.
    private sealed class ModelHttpHandler : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _https;
        private readonly HttpMessageInvoker _loopback;
        private readonly Func<string, CancellationToken, ValueTask<IPAddress[]>> _resolve;

        internal ModelHttpHandler(Func<string, CancellationToken, ValueTask<IPAddress[]>>? resolve)
        {
            _resolve = resolve ?? ResolveHostAsync;
            _https = new HttpMessageInvoker(new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true);
            _loopback = new HttpMessageInvoker(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                ConnectCallback = ConnectLoopbackAsync
            }, disposeHandler: true);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri;
            return uri is null || !uri.IsAbsoluteUri || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
                ? throw new HttpRequestException("Invalid model request URI.")
                : uri.Scheme == Uri.UriSchemeHttps
                    ? _https.SendAsync(request, cancellationToken)
                    : uri.Scheme == Uri.UriSchemeHttp && IsLoopback(uri)
                        ? _loopback.SendAsync(request, cancellationToken)
                        : throw new HttpRequestException("Refusing plaintext HTTP request to a non-loopback endpoint.");
        }

        private async ValueTask<Stream> ConnectLoopbackAsync(SocketsHttpConnectionContext context, CancellationToken token)
        {
            var uri = context.InitialRequestMessage.RequestUri;
            if (uri is null || uri.Scheme != Uri.UriSchemeHttp || !IsLoopback(uri))
                throw new HttpRequestException("Refusing non-loopback plaintext HTTP connection.");

            var host = context.DnsEndPoint.Host;
            IPAddress[] candidates;
            if (host == "127.0.0.1")
            {
                candidates = [IPAddress.Loopback];
            }
            else if (host is "::1" or "[::1]")
            {
                candidates = [IPAddress.IPv6Loopback];
            }
            else if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                candidates = await _resolve(host, token);
                if (candidates.Length == 0 || candidates.Any(ip => !IsStrictLoopbackIp(ip)))
                {
                    throw new HttpRequestException(
                        "Refusing plaintext HTTP connection because localhost did not resolve exclusively to loopback.");
                }
            }
            else
            {
                throw new HttpRequestException("Refusing plaintext HTTP connection to a non-loopback host.");
            }

            Exception? lastError = null;
            foreach (var address in candidates)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException error) when (!token.IsCancellationRequested)
                {
                    socket.Dispose();
                    lastError = error;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            throw new HttpRequestException("Could not connect to local loopback model service.", lastError);
        }

        private static bool IsStrictLoopbackIp(IPAddress address)
        {
            return address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback);
        }

        private static async ValueTask<IPAddress[]> ResolveHostAsync(string host, CancellationToken token)
        {
            return await Dns.GetHostAddressesAsync(host, token);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _https.Dispose();
                _loopback.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
