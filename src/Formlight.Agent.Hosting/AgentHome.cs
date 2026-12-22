using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Execution;

namespace Formlight.Agent.Hosting;

/// <summary>Local storage and workspace registration shared by the two Agent entry points.</summary>
public sealed class AgentHome
{
    private readonly string _directory;
    private readonly string _settingsFile;

    /// <summary>History inspection does not require a readable model configuration.</summary>
    public AgentHome(string settingsFile)
    {
        _settingsFile = Path.GetFullPath(settingsFile);
        _directory = Path.GetDirectoryName(_settingsFile)!;
        Conversations = Path.Combine(_directory, "conversations");
        Store = new ConversationStore(Conversations);
    }

    /// <summary>Private history directory, including the Web host's job archives.</summary>
    public string Conversations { get; }

    /// <summary>Local workspace bookmarks, separate from API credentials and turn history.</summary>
    public string WorkspaceFile => Path.Combine(_directory, "workspaces.json");

    /// <summary>Conversation checkpoints in this home.</summary>
    public ConversationStore Store { get; }

    /// <summary>Open the registry when the caller needs models or workspace protection.</summary>
    public ProviderCatalog OpenProviders()
    {
        return new ProviderCatalog(_settingsFile);
    }

    /// <summary>Register local checkouts with the same protected paths and recovery location in both hosts.</summary>
    public Task<WorkspaceCatalog> CreateCatalogAsync(IEnumerable<ProjectDefinition> projects,
        string[] protectedPaths, CancellationToken token)
    {
        return WorkspaceCatalog.CreateAsync(projects, Path.Combine(_directory, "recovery"), token,
            [.. protectedPaths, Conversations, WorkspaceFile]);
    }

    /// <summary>Reject roots inside private directories before the catalog checks the opposite containment.</summary>
    public bool IsPrivateDirectory(string root)
    {
        return ProjectWorkspace.ContainsPath(Conversations, root) ||
            ProjectWorkspace.ContainsPath(Path.Combine(_directory, "credentials"), root);
    }
}
