using System.Text;
using System.Text.RegularExpressions;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Execution;

namespace Formlight.Agent.Hosting;

/// <summary>Preview only: expansion never runs shell commands or sends model requests.</summary>
public sealed record CommandPreview(string Source, string Text);

/// <summary>Bounded local command templates. Project names override global names.</summary>
public static partial class CommandTemplates
{
    private static readonly HashSet<string> Reserved = new(["compact", "btw", "help", "clear", "reset", "exit", "quit"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Resolve a template from the verified project or configuration directory.</summary>
    public static async Task<CommandPreview> PreviewAsync(ProviderCatalog providers, IWorkspaceSession session, string invocation, CancellationToken token)
    {
        var arguments = Split(invocation);
        if (arguments.Length == 0 || !arguments[0].StartsWith('/') ||
            !SkillDirectory.ValidName(arguments[0][1..]) || Reserved.Contains(arguments[0][1..]))
        {
            throw new InvalidDataException("使用 /name 参数；内置命令不可覆盖。");
        }
        var name = arguments[0][1..];
        var workspace = session.LocalWorkspace ?? throw new InvalidDataException("命令模板预览仅支持本机目录。");
        workspace.VerifyIdentity();
        var source = "project/.agents/commands/" + name + ".md";
        string template;
        try
        {
            template = await SkillDirectory.ReadInstructionsAsync(Path.Combine(workspace.Root, ".agents", "commands", name + ".md"),
                providers.ProtectedPaths(), token);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            source = "global/commands/" + name + ".md";
            template = await SkillDirectory.ReadInstructionsAsync(Path.Combine(Path.GetDirectoryName(providers.InstructionsFile)!, "commands", name + ".md"),
                providers.ProtectedPaths(), token);
        }
        workspace.VerifyIdentity();
        var values = arguments[1..];
        var expanded = Parameter().Replace(template, match =>
        {
            if (match.Value == "$ARGUMENTS")
                return string.Join(' ', values);
            var index = match.Value[1] - '1';
            return index < values.Length ? values[index] : throw new InvalidDataException($"缺少参数 {index + 1}。");
        });
        if (string.IsNullOrWhiteSpace(expanded) || expanded.Length > 32768)
            throw new InvalidDataException("展开结果为空或超过 32768 字符。");
        // A template must not implicitly change the turn into an internal command.
        return expanded.TrimStart().StartsWith('/') && Split(expanded) is [var first, ..] && Reserved.Contains(first[1..])
            ? throw new InvalidDataException("模板不可展开为内置命令。")
            : new(source, expanded);
    }

    [GeneratedRegex(@"\$ARGUMENTS\b|\$[1-9](?![0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex Parameter();

    private static string[] Split(string text)
    {
        if (text.Length > 32768)
            throw new InvalidDataException("命令过长。");
        var tokens = new List<string>();
        var word = new StringBuilder();
        var quote = '\0';
        var started = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\'' or '\\')
            {
                word.Append(text[++i]);
                started = true;
            }
            else if (quote != '\0')
            {
                if (c == quote)
                    quote = '\0';
                else
                    word.Append(c);
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                started = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (started)
                {
                    tokens.Add(word.ToString());
                    word.Clear();
                    started = false;
                }
            }
            else
            {
                word.Append(c);
                started = true;
            }
        }
        if (quote != '\0')
            throw new InvalidDataException("引号未闭合。");
        if (started)
            tokens.Add(word.ToString());
        return tokens.Count <= 17 ? [.. tokens] : throw new InvalidDataException("最多 16 个参数。");
    }
}
