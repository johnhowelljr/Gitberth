namespace Gitberth.Cli;

/// <summary>What the command line exits with, so a script can tell what happened (docs/guides/cli.md lists them).</summary>
public static class ExitCodes
{
    /// <summary>It worked.</summary>
    public const int Ok = 0;
    /// <summary>Gitberth refused it or it failed: a deploy that failed, a name that's taken, an upload it didn't take.</summary>
    public const int Failed = 1;
    /// <summary>The command line itself was wrong: an unknown command or option, a missing argument.</summary>
    public const int Usage = 2;
    /// <summary>Not signed in, or Gitberth didn't take the token (unknown, revoked or expired).</summary>
    public const int SignIn = 3;
    /// <summary>The token's access doesn't allow it (a Read token deploying, say).</summary>
    public const int Access = 4;
    /// <summary>What it names isn't there: an app, a deploy, a preview, a site.</summary>
    public const int NotFound = 5;
    /// <summary>Gitberth couldn't be reached at its address.</summary>
    public const int Unreachable = 6;
}

/// <summary>A command that ends with a sentence for the person and an exit code.</summary>
public sealed class CliException(int exitCode, string message) : Exception(message)
{
    public int ExitCode { get; } = exitCode;

    public static CliException Usage(string message) => new(ExitCodes.Usage, message);
}

/// <summary>Where the command line reads and writes: the console, or a test's buffers.</summary>
public interface ITerminal
{
    TextWriter Out { get; }
    TextWriter Error { get; }
    /// <summary>A line typed (or piped) in; null at the end of the input.</summary>
    string? ReadLine();
    /// <summary>A line typed without showing it (a token); piped input is read as a plain line.</summary>
    string? ReadSecret();
    /// <summary>Someone is typing: questions can be asked.</summary>
    bool Interactive { get; }
}

/// <summary>The real console.</summary>
public sealed class ConsoleTerminal : ITerminal
{
    public TextWriter Out => Console.Out;
    public TextWriter Error => Console.Error;
    public bool Interactive => !Console.IsInputRedirected;

    public string? ReadLine() => Console.ReadLine();

    public string? ReadSecret()
    {
        if (Console.IsInputRedirected) return Console.ReadLine();
        var typed = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (typed.Length > 0) typed.Length--;
                continue;
            }
            if (!char.IsControl(key.KeyChar)) typed.Append(key.KeyChar);
        }
        Console.Error.WriteLine();
        return typed.ToString();
    }
}
