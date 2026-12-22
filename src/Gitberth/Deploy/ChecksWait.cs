namespace Gitberth.Deploy;

/// <summary>
/// The wait itself: a built deploy reads its commit's checks every 20 to 30 seconds (<see cref="Every"/>, give or take a
/// fifth) until the gate's verdict comes. Passed: it returns, and the deploy goes on to take over. Failed, or not done
/// after the gate's minutes: it throws a <see cref="DeployException"/> that says why, so the deploy ends Failed before
/// anything that runs was touched. A host that couldn't be read is asked again at the next look; one whose rate limit is
/// used up is left alone as long as it asked (else a minute, doubling up to ten). Cancelling the deploy ends the wait at
/// once. The clock and the pause are the class's own, so tests play the time instead of sleeping it.
/// </summary>
public sealed class ChecksWaiter(ICommitChecks reader)
{
    /// <summary>How often the checks are read: every 25 seconds, give or take a fifth. Shorter in Gitberth's own e2e rig.</summary>
    internal TimeSpan Every { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>The longest a used-up rate limit leaves the host alone when it didn't say how long.</summary>
    internal static readonly TimeSpan LongestBackoff = TimeSpan.FromMinutes(10);

    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    /// <summary>A number from 0 to 1, for the pause's give or take.</summary>
    internal Func<double> Jitter { get; set; } = Random.Shared.NextDouble;

    /// <summary>
    /// Waits for <paramref name="sha"/>'s checks on its repo's host as <paramref name="gate"/> says, telling
    /// <paramref name="progress"/> each new line ("Waiting for checks: build (in progress)") and writing it to the log.
    /// </summary>
    /// <returns>The line that let it go live: "Checks passed: build, test".</returns>
    /// <exception cref="DeployException">A wanted check failed, or they weren't all done in time.</exception>
    public async Task<string> WaitAsync(ChecksGate gate, string owner, string repo, string sha, Func<string, Task> progress, DeployLog log, CancellationToken ct)
    {
        var start = Now();
        var limit = TimeSpan.FromMinutes(gate.Minutes);
        string? shown = null;
        string? problem = null;
        ChecksVerdict? last = null;
        var backoff = TimeSpan.Zero;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var pause = Pause();
            try
            {
                var verdict = ChecksWords.Judge(gate, await reader.ReadAsync(owner, repo, sha, ct));
                last = verdict;
                problem = null;
                backoff = TimeSpan.Zero;
                if (verdict.Outcome == ChecksOutcome.Passed)
                {
                    log.Step(verdict.Line);
                    return verdict.Line;
                }
                if (verdict.Outcome == ChecksOutcome.Failed) throw new DeployException(verdict.Line);
                if (verdict.Line != shown)
                {
                    shown = verdict.Line;
                    log.Line(verdict.Line);
                    await progress(verdict.Line);
                }
            }
            catch (ChecksReadException ex)
            {
                if (ex.Message != problem)
                {
                    problem = ex.Message;
                    log.Line($"warning: the checks couldn't be read, so Gitberth asks again: {ex.Message}");
                    shown = $"Waiting for checks: they couldn't be read just now ({ex.Message})";
                    await progress(shown);
                }
                if (ex.RateLimited)
                {
                    backoff = ex.Wait ?? (backoff == TimeSpan.Zero ? TimeSpan.FromMinutes(1) : backoff * 2);
                    if (backoff > LongestBackoff && ex.Wait is null) backoff = LongestBackoff;
                    if (backoff > pause) pause = backoff;
                }
            }
            var waited = Now() - start;
            if (waited >= limit) throw new DeployException(ChecksWords.TimedOut(gate.Minutes, last, problem));
            // The last look comes at the deadline itself.
            var left = limit - waited;
            await Delay(pause < left ? pause : left, ct);
        }
    }

    // 20 to 30 seconds (a fifth either side of Every), so deploys that wait together don't ask the host at once.
    private TimeSpan Pause() => Every * (0.8 + 0.4 * Jitter());

    /// <summary>The wait's first line in the log: what it waits for, and for how long at most.</summary>
    public static string Starting(ChecksGate gate, string sha, string app) =>
        $"Waiting for {(gate.Mode == ChecksMode.Named ? $"the checks {ChecksWords.List(gate.NameList)}" : "every check")} on {sha[..Math.Min(7, sha.Length)]} "
        + $"to pass before {app} goes live (up to {gate.Minutes} minute{(gate.Minutes == 1 ? "" : "s")}). The running version stays until then.";
}
