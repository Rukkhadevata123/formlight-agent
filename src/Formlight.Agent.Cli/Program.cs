using Formlight.Agent.Cli;

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += OnCancel;
try
{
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
