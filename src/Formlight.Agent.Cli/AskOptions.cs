using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Models;

namespace Formlight.Agent.Cli;

internal sealed record AskOptions(string Project, string Workspace, string? Root, string? Service, string Settings,
    string? Question, bool Editing, Guid? Conversation, Guid? Reviewed, bool ConfirmWorkspace, string? Provider = null,
    string? Model = null, string? Effort = null, string? Preset = null, bool Record = false)
{
    internal ReviewTarget? Review { get; init; }
    internal bool Planning { get; init; }
    internal Guid? PlanApproval { get; init; }
    internal string? WebProvider { get; init; }
    internal string[] Files { get; init; } = [];
    internal string[] Quotes { get; init; } = [];
    internal string[] Images { get; init; } = [];
    internal string[] RulePaths { get; init; } = [];
    internal string[] Skills { get; init; } = [];
    internal bool AllowHistoryTransfer { get; init; }
    internal bool PreviewCommand { get; init; }

    internal static AskOptions? Parse(string[] args)
    {
        if (args is not ["ask" or "edit" or "plan" or "review" or "history", ..])
            return null;

        var review = args[0] == "review";
        var history = args[0] == "history";
        if (history && args is ["history", var conversationId, "--settings", var settingsPath] &&
            Guid.TryParse(conversationId, out _))
        {
            args = ["history", "--settings", settingsPath, conversationId];
        }
        Dictionary<string, string> options = [];
        List<string> files = [], images = [], quotes = [], paths = [], skills = [];
        var i = 1;
        var confirm = false;
        var record = false;
        var transfer = false;
        var preview = false;
        while (i < args.Length && args[i].StartsWith("--", StringComparison.Ordinal))
        {
            var name = args[i++];
            if (!history && name is "--file" or "--image" or "--quote" or "--rule-path" or "--skill")
            {
                if (i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                    return null;
                (name switch { "--file" => files, "--image" => images, "--rule-path" => paths, "--skill" => skills, _ => quotes }).Add(args[i++]);
                if (files.Count > TurnInputs.FileLimit || images.Count > TurnInputs.ImageLimit || quotes.Count > 3 || paths.Count > 32 || skills.Count > 4)
                    return null;
                continue;
            }
            if (name == "--record" && !record && !history)
            {
                record = true;
                continue;
            }
            if (name == "--allow-history-transfer" && !transfer && !history)
            {
                transfer = true;
                continue;
            }
            if (name == "--preview-command" && !preview && !history)
            {
                preview = true;
                continue;
            }
            if (name == "--confirm-workspace" && !confirm && !history)
            {
                confirm = true;
                continue;
            }
            if (name != "--settings" && !(review && name is "--commit" or "--base") && (history || name is not ("--provider" or "--resume" or "--reviewed" or "--root"
                or "--project" or "--workspace" or "--minimcp-config" or "--model" or "--effort" or "--preset" or "--web" or "--approve-plan")))
            {
                return null;
            }
            if (i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal)
                || !options.TryAdd(name, args[i++]))
            {
                return null;
            }
        }

        var settings = options.GetValueOrDefault("--settings", ProviderCatalog.DefaultPath);
        if (history)
        {
            return i == args.Length ? new("", "", null, null, settings, null, false, null, null, false)
                : i + 1 == args.Length && Guid.TryParse(args[i], out var id)
                ? new("", "", null, null, settings, null, false, id, null, false) : null;
        }
        if (review && (options.ContainsKey("--commit") && options.ContainsKey("--base") || options.ContainsKey("--minimcp-config")))
            return null;
        if (review && i == args.Length)
            args = [.. args, "请审查所选差异，优先核对引入的回归。"];
        if (i + 1 != args.Length || string.IsNullOrWhiteSpace(args[i]))
            return null;

        Guid? resume = null;
        Guid? reviewed = null;
        if (options.TryGetValue("--resume", out var conversation))
        {
            if (!Guid.TryParse(conversation, out var id))
                return null;
            resume = id;
        }
        if (options.TryGetValue("--reviewed", out var previous))
        {
            if (!resume.HasValue || !Guid.TryParse(previous, out var id))
                return null;
            reviewed = id;
        }

        Guid? approval = null;
        if (options.TryGetValue("--approve-plan", out var version))
        {
            if (args[0] != "edit" || !resume.HasValue || !Guid.TryParse(version, out var parsed) || parsed == Guid.Empty)
                return null;
            approval = parsed;
        }
        if (args[0] == "plan" && options.ContainsKey("--web"))
            return null;
        var service = options.GetValueOrDefault("--minimcp-config");
        var root = options.GetValueOrDefault("--root");
        var project = options.GetValueOrDefault("--project");
        var workspace = options.GetValueOrDefault("--workspace");
        if (service is not null || project is not null || workspace is not null)
        {
#if INCLUDE_MINIMCP
            if (service is null || project is null || workspace is null || root is not null || confirm && !resume.HasValue)
                return null;
#else
            return null;
#endif
        }
        else if (confirm)
        {
            return null;
        }
        return new(project ?? "local", workspace ?? "main", service is null ? root ?? Environment.CurrentDirectory : null,
            service, settings, args[i], args[0] == "edit", resume, reviewed, confirm, options.GetValueOrDefault("--provider"),
            options.GetValueOrDefault("--model"), options.GetValueOrDefault("--effort"), options.GetValueOrDefault("--preset"), record)
        {
            Planning = args[0] == "plan",
            RulePaths = [.. paths],
            Skills = [.. skills],
            AllowHistoryTransfer = transfer,
            PreviewCommand = preview,
            PlanApproval = approval,
            Files = [.. files],
            WebProvider = options.GetValueOrDefault("--web"),
            Images = [.. images],
            Quotes = [.. quotes],
            Review = review ? new(options.GetValueOrDefault("--commit"), options.GetValueOrDefault("--base")) : null
        };
    }
}
