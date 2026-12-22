using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;

namespace Gitberth.Cli;

/// <summary>Where the command line signs in: Gitberth's address and an API token, and where each came from.</summary>
public sealed record SignIn(string Url, string Token, string From);

/// <summary>
/// The saved sign-in: <c>gitberth/config.json</c> in the user's config folder (%APPDATA% on Windows, $XDG_CONFIG_HOME or
/// ~/.config on Linux and macOS), or the file GITBERTH_CONFIG names. Only its user can read it: 0600 on Linux and macOS
/// (its folder 0700), and on Windows an access list with the user alone. GITBERTH_URL and GITBERTH_TOKEN, when set, win
/// over what it holds.
/// </summary>
public sealed class CliConfig(Func<string, string?> env)
{
    public const string UrlVariable = "GITBERTH_URL";
    public const string TokenVariable = "GITBERTH_TOKEN";
    public const string ConfigVariable = "GITBERTH_CONFIG";

    public string Path => env(ConfigVariable) is { Length: > 0 } named
        ? named
        : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "gitberth", "config.json");

    /// <summary>The saved address and token (either may be missing); a file that can't be read is said as such.</summary>
    public (string? Url, string? Token) Read()
    {
        if (!File.Exists(Path)) return (null, null);
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(Path)) as JsonObject;
            return (node?["url"]?.GetValue<string>(), node?["token"]?.GetValue<string>());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            throw new CliException(ExitCodes.SignIn, $"{Path} can't be read ({ex.Message.TrimEnd('.')}). Run gitberth login again.");
        }
    }

    /// <summary>The sign-in to use: the variables over the saved file; not signed in is exit code 3.</summary>
    public SignIn Resolve()
    {
        var (savedUrl, savedToken) = Read();
        var url = env(UrlVariable) is { Length: > 0 } u ? u : savedUrl;
        var token = env(TokenVariable) is { Length: > 0 } t ? t : savedToken;
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token))
            throw new CliException(ExitCodes.SignIn, "Not signed in: run gitberth login (or set GITBERTH_URL and GITBERTH_TOKEN).");
        var from = env(TokenVariable) is { Length: > 0 } ? TokenVariable : Path;
        return new SignIn(NormalizeUrl(url) ?? throw new CliException(ExitCodes.SignIn, $"{url} isn't an address Gitberth can have. Run gitberth login again."), token.Trim(), from);
    }

    /// <summary>Saves the address and token, readable by the user alone.</summary>
    public void Save(string url, string token)
    {
        var path = Path;
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
        }
        else if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var text = new JsonObject { ["url"] = url, ["token"] = token }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n";
        WritePrivate(path, text);
    }

    /// <summary>Writes a file only its user can read (the saved sign-in, a pulled .env.local), replacing what's there.</summary>
    public static void WritePrivate(string path, string text)
    {
        var temp = path + ".new";
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(temp, text);
            UserOnly(temp);
        }
        else
        {
            File.Delete(temp);
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            };
            using (var stream = new FileStream(temp, options))
            using (var writer = new StreamWriter(stream))
                writer.Write(text);
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Removes the saved sign-in; false when there was none.</summary>
    public bool Remove()
    {
        if (!File.Exists(Path)) return false;
        File.Delete(Path);
        return true;
    }

    /// <summary>
    /// An address as typed (192.168.1.10:8080, http://gitberth.example.com/, a link to a page of it) as Gitberth's root:
    /// http:// when no scheme is given, without a path. Null for one that can't be.
    /// </summary>
    public static string? NormalizeUrl(string? typed)
    {
        var text = (typed ?? "").Trim();
        if (text.Length == 0) return null;
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0) return null;
        return uri.GetLeftPart(UriPartial.Authority);
    }

    // The file's access list: its user alone, nothing inherited from the folder.
    [SupportedOSPlatform("windows")]
    private static void UserOnly(string path)
    {
        if (WindowsIdentity.GetCurrent().User is not { } user) return;
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(user);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }
}
