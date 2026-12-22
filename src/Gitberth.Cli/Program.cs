using Gitberth.Cli;

// Ctrl+C ends a command that waits (logs -f, a deploy being followed) with exit code 0; Gitberth carries on with what it
// was asked to do.
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};
return await new Cli(new CliHost { Terminal = new ConsoleTerminal() }).RunAsync(args, stop.Token);
