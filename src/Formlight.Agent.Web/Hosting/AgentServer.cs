using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Web.Components;
using Formlight.Agent.Web.Components.Composition;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace Formlight.Agent.Web.Hosting;

/// <summary>Run an authenticated, loopback-only Blazor host. Tests can supply a simulated model transport.</summary>
public static class AgentServer
{
    /// <summary>Run until shutdown. The host owns the optional transport and all open workspaces.</summary>
    public static async Task RunAsync(string[] args, HttpMessageHandler? transport = null, CancellationToken token = default)
    {
        var options = await WebOptions.LoadAsync(args, token);
        var origin = $"http://127.0.0.1:{options.Port}";
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(App).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.WebHost.UseStaticWebAssets();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Configure(new ConfigurationBuilder().Build());
            server.Listen(IPAddress.Loopback, options.Port);
        });
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        // A restart retires the protection key. Never deserialize another run's antiforgery token.
        var csrfScope = $"Formlight.Agent.Csrf.{options.Port}";
        var csrfCookie = $"{csrfScope}.{Guid.NewGuid():N}";
        builder.Services.AddAntiforgery(o => o.Cookie.Name = csrfCookie);
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
        {
            o.LoginPath = "/login";
            o.Cookie.Name = $"Formlight.Agent.Session.{options.Port}";
            o.Cookie.SameSite = SameSiteMode.Strict;
        });
        builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(
            new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        builder.Services.AddRazorComponents().AddInteractiveServerComponents()
            .AddHubOptions(o => o.MaximumReceiveMessageSize = 8 * AgentDesk.MaxPromptCharacters);
        builder.Services.AddScoped<ComposerDrafts>();
        builder.Services.AddScoped<DeskInterop>();
        builder.Services.AddSingleton(services => new AgentDesk(options,
            transport ?? ModelEndpoint.CreateTransport(),
            services.GetRequiredService<IHostApplicationLifetime>(), services.GetRequiredService<ILogger<AgentDesk>>()));

        var app = builder.Build();
        await using var lifetime = app;
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            var headers = request.Headers;
            if (request.Host != new HostString("127.0.0.1", options.Port)
                || headers.ContainsKey("X-Forwarded-For") || headers.ContainsKey("Forwarded") || headers.ContainsKey("CF-Ray")
                || (headers.Origin.Count > 0 && headers.Origin.ToString() != origin))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            context.Response.Headers.XFrameOptions = "DENY";
            context.Response.Headers.CacheControl = "no-cache, no-store";
            context.Response.Headers.Pragma = "no-cache";
            if (HttpMethods.IsGet(request.Method) && request.Path == "/login")
            {
                foreach (var name in request.Cookies.Keys)
                {
                    if (name != csrfCookie && (name == csrfScope || name.StartsWith(csrfScope + ".", StringComparison.Ordinal)))
                        context.Response.Cookies.Delete(name);
                }
            }
            await next(context);
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapStaticAssets().AllowAnonymous();
        app.MapGet("/jobs/{conversation:guid}/{operation:guid}/{file}", (AgentDesk desk, Guid conversation,
            Guid operation, string file) =>
        {
            if (!desk.Threads().Any(item => item.Id == conversation))
                return Results.NotFound();
            var stream = desk.Jobs.Download(conversation, operation, file, out var name);
            return stream is null ? Results.NotFound() : Results.File(stream, "application/octet-stream", name);
        });
        app.MapGet("/export/{conversation:guid}", (AgentDesk desk, Guid conversation, string? format) =>
        {
            ExportFormat? chosen = format?.ToLowerInvariant() switch
            {
                null or "" or "markdown" or "md" => ExportFormat.Markdown,
                "jsonl" => ExportFormat.Jsonl,
                _ => null
            };
            if (chosen is null)
                return Results.BadRequest();
            try
            {
                var doc = desk.ExportConversation(conversation, chosen.Value);
                return Results.File(Encoding.UTF8.GetBytes(doc.Content), doc.ContentType, doc.FileName);
            }
            catch (InvalidDataException)
            {
                return Results.NotFound();
            }
        });
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        app.MapPost("/login", async (HttpContext context, [FromForm] string? accessCode, [FromForm] string? returnUrl) =>
        {
            if (accessCode?.Trim() is not { Length: 32 } entered ||
                !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(code), Encoding.ASCII.GetBytes(entered)))
            {
                return Results.LocalRedirect("/login?invalid=true");
            }
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "owner")],
                CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(new ClaimsPrincipal(identity));
            return Results.LocalRedirect(Microsoft.AspNetCore.Http.HttpResults.RedirectHttpResult.IsLocalUrl(returnUrl)
                ? returnUrl : "/");
        }).AllowAnonymous();

        // Load history before advertising the listener. Writers are acquired on demand.
        _ = app.Services.GetRequiredService<AgentDesk>();
        using var started = app.Lifetime.ApplicationStarted.Register(() =>
        {
            Console.WriteLine($"Formlight Agent {origin}");
            Console.WriteLine($"Access code: {code}");
        });
        await app.StartAsync(token);
        await app.WaitForShutdownAsync(token);
    }
}
