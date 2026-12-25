using System.Runtime.CompilerServices;

namespace Formlight.Agent.Checks.Fixtures;

internal static class CheckAssert
{
    internal static void Expect(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    internal static void Reject(Action action, [CallerMemberName] string check = "", [CallerLineNumber] int line = 0)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException($"{check}:{line} accepted invalid or stale input.");
    }

    internal static async Task RejectAsync(Func<Task> action, [CallerMemberName] string check = "", [CallerLineNumber] int line = 0)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException($"{check}:{line} accepted invalid or stale input.");
    }
}
