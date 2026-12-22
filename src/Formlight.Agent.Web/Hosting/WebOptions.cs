using Formlight.Agent.Hosting;
using Formlight.Agent.Models;

namespace Formlight.Agent.Web.Hosting;

internal sealed record WebOptions(int Port, WorkspaceRegistry Workspaces, string? InitialProject,
    ProviderCatalog Providers, AgentHome Home)
{
    internal string Conversations => Home.Conversations;
    internal const string Usage = "Formlight.Agent.Web [--root PATH] [--workspace ID PATH]... [--settings PATH] [--port PORT]";

    internal static async Task<WebOptions> LoadAsync(string[] args, CancellationToken token)
    {
        var port = 8811;
        string? file = null;
        List<(string Id, string Path)> roots = [];
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var value) && value is > 0 and <= 65535:
                    port = value;
                    i++;
                    break;
                case "--settings" when i + 1 < args.Length && file is null:
                    file = Path.GetFullPath(args[++i]);
                    break;
                case "--root" when i + 1 < args.Length:
                    roots.Add(("local", Path.GetFullPath(args[++i])));
                    break;
                case "--workspace" when i + 2 < args.Length:
                    roots.Add((args[++i], Path.GetFullPath(args[++i])));
                    break;
                default:
                    throw new InvalidDataException(Usage);
            }
        }

        var home = new AgentHome(file ?? ProviderCatalog.DefaultPath);
        var providers = home.OpenProviders();
        var workspaces = new WorkspaceRegistry(home, providers);
        await workspaces.LoadAsync(roots, token);
        return new(port, workspaces, roots.Count > 0 ? roots[0].Id : null, providers, home);
    }
}
