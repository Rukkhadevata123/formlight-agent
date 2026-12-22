using Formlight.Agent.Web.Hosting;
using Formlight.Execution;

if (args is ["--help" or "-h"])
{
    Console.WriteLine(WebOptions.Usage);
    return 0;
}
try
{
    await AgentServer.RunAsync(args);
    return 0;
}
catch (InvalidDataException error)
{
    Console.Error.WriteLine(error.Message);
}
catch (System.Security.Cryptography.CryptographicException)
{
    Console.Error.WriteLine("Cannot unlock stored providers. Check the Windows account and provider key ring.");
}
catch (WorkspaceBusyException)
{
    Console.Error.WriteLine("Workspace busy. Choose another worktree or release its current writer.");
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkspaceException
    or System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
{
    Console.Error.WriteLine($"Cannot start Formlight Agent ({error.GetType().Name}). Check port, settings and workspace paths.");
}
return 1;
