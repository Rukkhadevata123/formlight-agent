using Formlight.Agent.Cli;
using Formlight.Agent.Models;

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += OnCancel;
try
{
    if (args is ["ask" or "edit" or "plan" or "goal" or "question" or "review" or "history" or "providers" or "models" or "recording" or "fork" or "remember" or "memories" or "forget", ..])
    {
        using var http = new HttpClient(ModelEndpoint.CreateTransport()) { Timeout = TimeSpan.FromDays(1) };
        return await new AskCommand(http).RunAsync(args, Console.Out, Console.Error, stop.Token);
    }
    return await ReplayCommand.RunAsync(args, Console.Out, Console.Error, stop.Token);
}
finally
{
    Console.CancelKeyPress -= OnCancel;
}

void OnCancel(object? sender, ConsoleCancelEventArgs args)
{
    args.Cancel = true;
    stop.Cancel();
}
