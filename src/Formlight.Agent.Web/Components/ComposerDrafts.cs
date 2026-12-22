namespace Formlight.Agent.Web.Components;

// Each browser circuit owns its unsent text. New conversations have one draft per project.
internal sealed class ComposerDrafts
{
    private readonly Dictionary<(string Project, Guid? Conversation), string> _text = [];

    internal string this[(string Project, Guid? Conversation) key]
    {
        get => _text.GetValueOrDefault(key, "");
        set
        {
            if (value.Length == 0)
                _text.Remove(key);
            else
                _text[key] = value;
        }
    }
}
