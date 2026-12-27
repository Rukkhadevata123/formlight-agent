using System.Text;
using Formlight.Agent.Cli;
using Formlight.Agent.Models;

if (Console.IsOutputRedirected || Console.IsErrorRedirected)
{
    try { Console.OutputEncoding = new UTF8Encoding(false); }
    catch (IOException) { }
}

using var stop = new CancellationTokenSource();
var gate = new Lock();
Task? cancellation = null;
Console.CancelKeyPress += OnCancel;
try
{
    if (args is [var command, ..] && AskCommand.Handles(command))
    {
        using var http = new HttpClient(ModelEndpoint.CreateTransport());
        http.Timeout = TimeSpan.FromDays(1);
        return await new AskCommand(http).RunAsync(args, Console.Out, Console.Error, stop.Token);
    }
    return await ReplayCommand.RunAsync(args, Console.Out, Console.Error, stop.Token);
}
finally
{
    Console.CancelKeyPress -= OnCancel;
    // A handler already dispatched by Console may still be waiting to run.
    Task pending;
    lock (gate)
        pending = cancellation ??= Task.CompletedTask;
    await pending;
}

void OnCancel(object? sender, ConsoleCancelEventArgs args)
{
    args.Cancel = true;
    lock (gate)
        cancellation ??= stop.CancelAsync();
}
