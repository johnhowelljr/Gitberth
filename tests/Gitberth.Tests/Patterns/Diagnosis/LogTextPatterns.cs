namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Diagnosis/LogText.cs: what comes before the words of a line in a deploy's log, and whose words they are.</summary>
public sealed class LogTextPatterns : IPatternTable
{
    private const string Type = "Gitberth.Diagnosis.LogText";

    public static IEnumerable<PatternCase> Cases =>
    [
        PatternCase.For(Type, "Time", "806544ef")
            .Matches("14:12:07 ==> Building gitberth/shop:3f9c2a1", ("0", "14:12:07 "))
            .Matches("00:00:00 ", ("0", "00:00:00 "))
            // Only the line's own: what an app wrote may begin with a time too.
            .FindsAll("14:12:07 09:30:00 ready", "14:12:07 ")
            .Rejects("14:12:07")
            .Rejects(" 14:12:07 ready")
            .Rejects("4:12:07 ready")
            .Rejects("14:12 ready")
            .Rejects("14-12-07 ready")
            .Rejects("2026-12-28 14:12:07 ready")
            .Rejects("14:12:07\tready")
            .Rejects(""),

        PatternCase.For(Type, "Colors", "26a8b036")
            .FindsAll("\u001B[31merror\u001B[0m TS2322", "\u001B[31m", "\u001B[0m")
            .FindsAll("\u001B[1;32m✓\u001B[39;49m", "\u001B[1;32m", "\u001B[39;49m")
            .Matches("\u001B[?25h", ("0", "\u001B[?25h"))
            .Matches("\u001B[K", ("0", "\u001B[K"))
            .Rejects("[31merror")
            .Rejects("\u001B]0;a window's title\u0007")
            .Rejects("\u001B[31")
            .Rejects("\u001B[3 1m")
            .Rejects(""),

        // BuildKit's plain lines: what the step's command wrote, how it failed, or BuildKit's own.
        PatternCase.For(Type, "Step", "14aee0f5")
            .Matches("#8 10.46 added 212 packages", ("step", "8"), ("wrote", " added 212 packages"), ("failed", null), ("own", null))
            .Matches("#12 0.993", ("step", "12"), ("wrote", ""), ("own", null))
            .Matches("#8 10.46   at done (async.js:1:14824)", ("wrote", "   at done (async.js:1:14824)"))
            .Matches("#8 ERROR: process \"/bin/sh -c npm run build\" did not complete successfully: exit code: 1", ("step", "8"),
                ("failed", "ERROR: process \"/bin/sh -c npm run build\" did not complete successfully: exit code: 1"), ("wrote", null), ("own", null))
            .Matches("#8 [build 3/5] RUN npm ci", ("step", "8"), ("own", "[build 3/5] RUN npm ci"), ("wrote", null), ("failed", null))
            .Matches("#8 DONE 63.2s", ("own", "DONE 63.2s"))
            .Matches("#8 CACHED", ("own", "CACHED"))
            // A command's own "ERROR: " comes after its time.
            .Matches("#8 1.2 ERROR: No matching distribution found", ("wrote", " ERROR: No matching distribution found"), ("failed", null))
            // Not a time: a version, or no fraction.
            .Matches("#8 1.2.3 is out", ("own", "1.2.3 is out"), ("wrote", null))
            .Matches("#8 12 modules", ("own", "12 modules"), ("wrote", null))
            .Rejects("8 10.46 added 212 packages")
            .Rejects("#8")
            .Rejects("# 8 comment")
            .Rejects("#eight 1.2 x")
            .Rejects(" #8 10.46 x")
            .Rejects("10.46 added 212 packages")
            .Rejects(""),

        PatternCase.For(Type, "Starting", "9af389fe")
            .Matches("Starting the new container")
            .Matches("Stopping the running version")
            .Matches("Sending the image to box")
            .Matches("Checking that it stays up for 15 seconds…")
            .Matches("Recreating the services that changed")
            .Matches("Running the release command: npx prisma migrate deploy", ("0", "Running the release command"))
            .Rejects("Building gitberth/shop:3f9c2a1")
            .Rejects("Restarting the new container")
            .Rejects("starting the new container")
            .Rejects("Starting")
            .Rejects("Stopping a build")
            .Rejects("Running the build")
            .Rejects(""),

        PatternCase.For(Type, "AppsOwn", "3d1a40b3")
            .Matches("Last output from the new container:", ("0", "Last output from "))
            .Matches("Last output from web:")
            .Matches("Running the release command in the new version, before it takes over: npm run migrate", ("0", "Running the release command"))
            .Rejects("The last output from the new container:")
            .Rejects("Last output:")
            .Rejects("Starting the new container")
            .Rejects("Running the build")
            .Rejects(""),
    ];
}
