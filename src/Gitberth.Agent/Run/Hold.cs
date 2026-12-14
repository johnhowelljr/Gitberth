using System.Globalization;

namespace Gitberth.Agent;

/// <summary>
/// A restore's new container (run --hold): its app doesn't start until Gitberth has put its data back into its volumes,
/// through the agent's own API (archive PUT), and then said so (POST /gitberth/start), which writes <see cref="DoneFile"/> in
/// the agent's folder (an archive never reaches that folder: it's the agent's own).
/// On a server a stopped container's volume can't be written from outside, and an app started on an empty one could set it
/// up as new before the data is back: so the agent answers while the app waits. Once only: a later start of the same
/// container (a restart, the server's boot) finds the file and starts the app at once. Nothing that says so within the
/// hold's limit (Gitberth stopped in the middle) ends the agent, and the container with it, so it shows as stopped and
/// never as running with no app; a stop meanwhile ends it the same way, the app never started.
/// </summary>
internal static class Hold
{
    /// <summary>The file that says the container's data is back and its app may start.</summary>
    public const string DoneFile = "hold-done";

    /// <summary>How long the agent waits for it by default (--hold-wait, in seconds, says otherwise).</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromHours(1);

    /// <summary>How it ended: the data is back, the container was stopped, or nothing said so in time.</summary>
    public enum Outcome
    {
        Released,
        Stopped,
        TimedOut,
    }

    /// <summary>Whether the data is back in this container (the file is there): the app starts at once.</summary>
    public static bool Released(string dir) => File.Exists(Path.Combine(dir, DoneFile));

    /// <summary>Says the data is back (POST /gitberth/start): the held app starts, and so does every later start's at once.</summary>
    public static void MarkDone(string dir)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, DoneFile), "restored\n");
    }

    /// <summary>Waits for the file, a stop, or the limit, whichever comes first.</summary>
    public static Outcome Until(string dir, ManualResetEventSlim stopped, TimeSpan limit, TimeSpan? poll = null)
    {
        var until = DateTime.UtcNow + limit;
        AgentThreads.Say($"held: the app starts once Gitberth has put its data back (for {limit.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s at most)");
        while (true)
        {
            if (Released(dir))
            {
                AgentThreads.Say("the app's data is back: the app starts");
                return Outcome.Released;
            }
            if (stopped.IsSet)
            {
                AgentThreads.Say("stopped while held: the app isn't started");
                return Outcome.Stopped;
            }
            if (DateTime.UtcNow >= until)
            {
                AgentThreads.Say("nothing put the app's data back in time: the agent ends, and the container with it; the app isn't started");
                return Outcome.TimedOut;
            }
            stopped.Wait(poll ?? TimeSpan.FromMilliseconds(200));
        }
    }
}
