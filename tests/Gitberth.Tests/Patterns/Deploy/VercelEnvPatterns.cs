namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Deploy/VercelEnv.cs: app code that asks process.env.VERCEL itself, so it isn't told the app runs on Vercel.</summary>
public sealed class VercelEnvPatterns : IPatternTable
{
    private const string Type = "Gitberth.Deploy.VercelEnv";

    // create-t3-app's src/env.js, cut short.
    private static readonly string T3Env = string.Join("\n",
        "import { createEnv } from \"@t3-oss/env-nextjs\";",
        "import { z } from \"zod\";",
        "",
        "export const env = createEnv({",
        "  server: {",
        "    NEXTAUTH_URL: z.preprocess(",
        "      (str) => process.env.VERCEL_URL ?? str,",
        "      process.env.VERCEL ? z.string() : z.string().url(),",
        "    ),",
        "  },",
        "});",
        "");

    public static IEnumerable<PatternCase> Cases =>
    [
        // process.env.VERCEL or process.env["VERCEL"], the bare name: VERCEL_URL and the other VERCEL_ names don't count.
        PatternCase.For(Type, "VercelCheck", "36bc1ad2")
            .Matches(T3Env, ("0", "process.env.VERCEL"))
            .Matches("if (process.env.VERCEL) {", ("0", "process.env.VERCEL"))
            .Matches("const onVercel = process.env.VERCEL === \"1\";", ("0", "process.env.VERCEL"))
            .Matches("return !!process.env.VERCEL", ("0", "process.env.VERCEL"))
            .Matches("const v = process.env['VERCEL'];", ("0", "process.env['VERCEL']"))
            .Matches("process.env[ \"VERCEL\" ]", ("0", "process.env[ \"VERCEL\" ]"))
            .Matches("process.env[\"VERCEL\"]", ("0", "process.env[\"VERCEL\"]"))
            .FindsAll("process.env.VERCEL_URL || process.env.VERCEL", "process.env.VERCEL")
            .Rejects("const url = process.env.VERCEL_URL;")
            .Rejects("if (process.env.VERCEL_ENV === \"production\") {")
            .Rejects("process.env.VERCEL2")
            .Rejects("process.env.VERCELx")
            .Rejects("process.env.vercel")
            .Rejects("process.env.VERCE")
            .Rejects("process.env['VERCEL_URL']")
            .Rejects("process.env[\"VERCEL\"")
            .Rejects("process.env['VERCEL' + suffix]")
            .Rejects("process.env[VERCEL]")
            .Rejects("process.env[`VERCEL`]")
            .Rejects("process.env")
            .Rejects("const env = process.env")
            .Rejects("const { VERCEL } = process.env;")
            .Rejects("process.env.NODE_ENV")
            .Rejects("process.envVERCEL")
            .Rejects("import.meta.env.VERCEL")
            .Rejects("")
            // A $ after the name (a JavaScript identifier's character) or a word glued on before process still counts:
            // nobody's code names things that way.
            .Matches("process.env.VERCEL$", ("0", "process.env.VERCEL"))
            .Matches("subprocess.env.VERCEL", ("0", "process.env.VERCEL")),
    ];
}
