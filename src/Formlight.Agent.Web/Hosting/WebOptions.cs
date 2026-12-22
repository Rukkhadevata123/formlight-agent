using Formlight.Agent.Models;
using Formlight.Execution;

namespace Formlight.Agent.Web.Hosting;

internal sealed record Checkout(string Id, string Name, string Identity);

internal sealed record WebOptions(int Port, WorkspaceCatalog Catalog, Checkout[] Checkouts,
    ProviderCatalog Providers, string Conversations)
{
    internal const string Usage = "Formlight.Agent.Web --root PATH [--workspace ID PATH]... [--settings PATH] [--port PORT]";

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

        if (roots.Count == 0)
            throw new InvalidDataException(Usage);
        file ??= ProviderCatalog.DefaultPath;
        var providers = new ProviderCatalog(file);
        var home = Path.GetDirectoryName(file)!;
        var vault = Path.Combine(home, "credentials");
        var conversations = Path.Combine(home, "conversations");
        if (roots.Any(root => ProjectWorkspace.ContainsPath(conversations, root.Path) || ProjectWorkspace.ContainsPath(vault, root.Path)))
            throw new InvalidDataException("Choose workspaces outside conversation storage.");
        var projects = roots.Select(r => new ProjectDefinition(new(r.Id), [new(new("main"), r.Path)]));
        var catalog = await WorkspaceCatalog.CreateAsync(projects, Path.Combine(home, "recovery"), token,
            [.. providers.ProtectedPaths(), conversations]);
        var choices = catalog.Targets.Select(target =>
        {
            var directory = catalog.GetWorkspace(target.Key);
            var identity = directory.Identity;
            return new Checkout(target.Key.ProjectId, Path.GetFileName(directory.Root), $"{identity.Device:X16}-{identity.File:X16}");
        }).ToArray();
        return new(port, catalog, choices, providers, conversations);
    }
}
