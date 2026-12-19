namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/MoveIn/Files/HerokuFiles.cs: Heroku's own language buildpacks, as an app's buildpack list names them.</summary>
public sealed class HerokuFilesPatterns : IPatternTable
{
    private const string Type = "Gitberth.MoveIn.Files.HerokuFiles";

    public static IEnumerable<PatternCase> Cases =>
    [
        // By its registry name (heroku/ruby), its GitHub repo (with .git or not, a / after it), or the registry's .tgz; any case.
        PatternCase.For(Type, "LanguageBuildpack", "b1872d05")
            .Matches("heroku/ruby", ("1", "heroku/"), ("2", "ruby"), ("3", null))
            .Matches("heroku/nodejs", ("2", "nodejs"))
            .Matches("heroku/python", ("2", "python"))
            .Matches("heroku/php", ("2", "php"))
            .Matches("heroku/go", ("2", "go"))
            .Matches("heroku/java", ("2", "java"))
            .Matches("heroku/gradle", ("2", "gradle"))
            .Matches("heroku/scala", ("2", "scala"))
            .Matches("heroku/clojure", ("2", "clojure"))
            .Matches("heroku/jvm", ("2", "jvm"))
            .Matches("heroku/dotnet", ("2", "dotnet"))
            .Matches("heroku/procfile", ("2", "procfile"))
            .Matches("https://github.com/heroku/heroku-buildpack-ruby", ("1", "https://github.com/heroku/heroku-buildpack-"), ("2", "ruby"), ("3", null))
            .Matches("https://github.com/heroku/heroku-buildpack-nodejs.git", ("2", "nodejs"), ("3", ".git"))
            .Matches("https://github.com/heroku/heroku-buildpack-python/", ("2", "python"))
            .Matches("https://buildpack-registry.s3.amazonaws.com/buildpacks/heroku/php.tgz",
                ("1", "https://buildpack-registry.s3.amazonaws.com/buildpacks/heroku/"), ("2", "php"), ("3", ".tgz"))
            .Matches("Heroku/Ruby", ("2", "Ruby"))
            .Matches("HTTPS://GITHUB.COM/HEROKU/HEROKU-BUILDPACK-GO", ("2", "GO"))
            // $ takes a final newline too: the names are trimmed before they get here.
            .Matches("heroku/ruby\n", ("0", "heroku/ruby"))
            .Rejects("")
            .Rejects("heroku/")
            .Rejects("heroku-community/apt")
            .Rejects("heroku/google-chrome")
            .Rejects("heroku/rubyx")
            .Rejects("heroku/ruby\n\n")
            .Rejects("xheroku/ruby")
            .Rejects("heroku/ruby.zip")
            .Rejects("heroku/ruby//")
            .Rejects("https://github.com/heroku/heroku-buildpack-google-chrome")
            .Rejects("https://github.com/heroku/heroku-buildpack-apt.git")
            .Rejects("https://github.com/jontewks/puppeteer-heroku-buildpack")
            .Rejects("https://github.com/acme/heroku-buildpack-ruby")
            .Rejects("http://github.com/heroku/heroku-buildpack-ruby")
            .Rejects("https://githubXcom/heroku/heroku-buildpack-ruby")
            .Rejects("https://buildpack-registry.s3.amazonaws.com/buildpacks/heroku-community/apt.tgz")
            .Rejects("https://buildpack-registry.s3XamazonawsXcom/buildpacks/heroku/php.tgz")
            .Rejects("https://buildpack-registry.s3.amazonaws.com/buildpacks/heroku/php.tgz.tgz"),
    ];
}
