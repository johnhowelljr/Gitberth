using System.Net.Mail;

namespace Gitberth.Notifications;

/// <summary>Where a notification goes. Saved by name: only ever appended. [B6] Telegram, Gotify and Pushover at the end.</summary>
public enum DestinationKind { Email, Discord, Slack, Ntfy, Webhook, Telegram, Gotify, Pushover }

/// <summary>
/// How Gitberth talks to a mail server: STARTTLS (port 587), no encryption, or TLS from the first byte (port 465, sent by
/// <see cref="ImplicitTlsSmtp"/>). Saved by name: only ever appended.
/// </summary>
public enum SmtpSecurity { StartTls, None, Tls }

/// <summary>
/// What a notification is about. Settings › Notifications turns each kind on or off; a test is always sent. Saved by name:
/// only ever appended. Down and BackUp come from the uptime checks (BackUp goes with Down, as Healthy with Unhealthy), and
/// CertificateExpiring from the certificate an uptime check saw. DiskLow and DiskOk are Docker's disk getting full and
/// having room again (DiskOk goes with DiskLow); BroughtBack and GaveUp the keep-running check starting an app again and
/// giving up on one (GaveUp goes with BroughtBack); TokenExpiring and TokenRefused a token Gitberth uses, about to expire
/// or refused by its service (TokenRefused goes with TokenExpiring). BackupFailed and BackupOk are an automatic backup
/// failing and working again (BackupOk goes with BackupFailed). UpdateAvailable is a new version of Gitberth or of an
/// app's image set to Tell me; GitberthUpdated and GitberthUpdateFailed how Gitberth's own update ended (both go with
/// UpdateAvailable). HighCpu and HighMemory are an app's CPU or memory staying above its alert's line, ResourcesOk both back
/// under it (both go with HighCpu); UnhealthyRestarted Gitberth restarting an app Docker says is unhealthy, or giving up.
/// </summary>
public enum NotifyEvent
{
    DeployFailed, DeploySucceeded, Crashed, Unhealthy, Healthy, Test, Down, BackUp, CertificateExpiring,
    DiskLow, DiskOk, BroughtBack, GaveUp, TokenExpiring, TokenRefused,
    // ---- builder A: automatic backups ----
    BackupFailed, BackupOk,
    // ---- builder A: updates ----
    UpdateAvailable, GitberthUpdated, GitberthUpdateFailed,
    // ---- builder A: health alerts and unhealthy restarts ----
    HighCpu, HighMemory, ResourcesOk, UnhealthyRestarted,
    // [builder B, B2] A scheduled command's run failed, or passed again after failing (JobOk goes with JobFailed).
    JobFailed, JobOk,
    // [builder B, logs that last] Sending logs to a destination of Settings › Logs failed for 10 minutes, or works again
    // (LogDrainOk goes with LogDrainFailed).
    LogDrainFailed, LogDrainOk,
    // The share of server errors (5xx) on an app's domains jumped in the 10 minutes after a deploy (Analytics.DeployErrorAlerts).
    ErrorsAfterDeploy,
}

/// <summary>How bad it is: the color of a Discord embed, an ntfy priority, the word in a webhook's JSON.</summary>
public enum NoticeLevel { Good, Info, Warning, Critical }

/// <summary>
/// One place notifications go: a mail address (through a mail server), a Discord or Slack channel (its webhook URL), an
/// ntfy topic, any URL that takes a JSON POST, a Telegram chat (through a bot), a Gotify server or a Pushover user. Saved
/// encrypted as a whole: a Discord or Slack webhook URL is itself the key to the channel, and so are tokens, keys and the
/// mail password.
/// </summary>
public sealed record Destination
{
    public string Id { get; init; } = NewId();
    public DestinationKind Kind { get; init; }
    /// <summary>What the list calls it; the kind's name when empty.</summary>
    public string Name { get; init; } = "";
    /// <summary>The webhook URL (Discord, Slack, Webhook), the topic's URL (ntfy), or the server's address (Gotify).</summary>
    public string Url { get; init; } = "";
    /// <summary>
    /// ntfy's access token or a webhook's bearer token (sent as Authorization, optional); a Telegram bot's token, a Gotify
    /// application's token or a Pushover application's API token (needed).
    /// </summary>
    public string? Token { get; init; }
    /// <summary>[B6] The Telegram chat its bot writes to: a number (a group's starts with -) or a public channel's @name.</summary>
    public string? ChatId { get; init; }
    /// <summary>[B6] The Pushover user or group key the message goes to.</summary>
    public string? UserKey { get; init; }
    public string? SmtpHost { get; init; }
    public int SmtpPort { get; init; } = 587;
    public SmtpSecurity Security { get; init; } = SmtpSecurity.StartTls;
    public string? SmtpUser { get; init; }
    public string? SmtpPassword { get; init; }
    /// <summary>The sender's address, "Gitberth &lt;gitberth@example.com&gt;" or just the address.</summary>
    public string? From { get; init; }
    /// <summary>One or more addresses, separated by commas, semicolons or new lines.</summary>
    public string? To { get; init; }

    public static string NewId() => Guid.NewGuid().ToString("N")[..12];

    public string Title => Name.Trim() is { Length: > 0 } name ? name : DestinationText.KindName(Kind);
}

/// <summary>
/// One message: what happened, to which app, and where to read more. Built by Gitberth from a deploy, a container event or
/// one of its own checks (Docker's disk, a token), then shaped for each channel by <see cref="NotificationFormats"/>.
/// </summary>
/// <param name="Title">One line: "Deploy of web failed".</param>
/// <param name="Text">A sentence or two: the error, the commit, what happens next.</param>
/// <param name="Link">The deploy log or the app's page on Gitberth; null when Gitberth's address isn't known yet.</param>
/// <param name="App">The app's name as Gitberth shows it; empty for a test, or a notice about no app (Docker's disk, a token).</param>
/// <param name="Container">Its container; null for a test, or a notice about no app.</param>
public sealed record Notice(NotifyEvent Event, NoticeLevel Level, string Title, string Text, string? Link, string App, string? Container, DateTime At)
{
    public int? AppId { get; init; }
    public int? DeploymentId { get; init; }
    public string? Commit { get; init; }
    public string? Trigger { get; init; }
    /// <summary>The deploy hook that started the deploy, by name; null for any other trigger.</summary>
    public string? Hook { get; init; }
    public bool Preview { get; init; }
    /// <summary>The address an uptime check asked (https://web.example.com/), for Down, BackUp and CertificateExpiring.</summary>
    public string? Address { get; init; }
    /// <summary>
    /// The token or sign-in a TokenExpiring or TokenRefused notice is about: github, gitlab, cloudflare, registry:&lt;host&gt;
    /// or api-token:&lt;name&gt;. Never the token itself.
    /// </summary>
    public string? Credential { get; init; }
    /// <summary>When that token expires, or expired, when its service says.</summary>
    public DateTimeOffset? Expires { get; init; }
}

/// <summary>How a delivery went, kept per channel (in memory) for Settings to show.</summary>
public sealed record Delivery(DateTime At, bool Ok, string Title, string? Error);

/// <summary>Names and checks for channels, as Settings shows them.</summary>
public static partial class DestinationText
{
    public static string KindName(DestinationKind kind) => kind switch
    {
        DestinationKind.Email => "Email",
        DestinationKind.Discord => "Discord",
        DestinationKind.Slack => "Slack",
        DestinationKind.Ntfy => "ntfy",
        // [B6]
        DestinationKind.Telegram => "Telegram",
        DestinationKind.Gotify => "Gotify",
        DestinationKind.Pushover => "Pushover",
        _ => "Webhook",
    };

    /// <summary>
    /// Where it goes, safe to show: the mail addresses, or the URL's host with its secret part left out (a Discord or
    /// Slack webhook URL is the channel's key; an ntfy topic is a shared secret too); a Telegram chat, a Gotify server, or
    /// the start of a Pushover user key. Never a token.
    /// </summary>
    public static string Target(Destination c) => c.Kind switch
    {
        DestinationKind.Email => $"{string.Join(", ", Addresses(c.To))} via {c.SmtpHost}",
        DestinationKind.Ntfy when Uri.TryCreate(c.Url, UriKind.Absolute, out var u) => $"{u.Host}/{Hide(u.AbsolutePath.Trim('/'))}",
        // [B6]
        DestinationKind.Telegram => $"chat {c.ChatId}",
        DestinationKind.Pushover => $"user {Hide(c.UserKey ?? "")}",
        DestinationKind.Gotify when Uri.TryCreate(c.Url, UriKind.Absolute, out var u) => $"{u.Scheme}://{u.Host}{(u.IsDefaultPort ? "" : $":{u.Port}")}{u.AbsolutePath.TrimEnd('/')}",
        _ when Uri.TryCreate(c.Url, UriKind.Absolute, out var u) => $"{u.Scheme}://{u.Host}{(u.IsDefaultPort ? "" : $":{u.Port}")}/…",
        _ => "",
    };

    // The first two characters of an ntfy topic, enough to tell two apart.
    private static string Hide(string topic) => topic.Length <= 2 ? "••••" : topic[..2] + "••••";

    /// <summary>The addresses in a To field: split on commas, semicolons and new lines, blanks left out.</summary>
    public static List<string> Addresses(string? text) =>
        (text ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>What's wrong with a channel as it would be saved, or null when it can be used.</summary>
    public static string? Problem(Destination c)
    {
        if (c.Name.Length > 60) return "Keep the name to 60 characters.";
        switch (c.Kind)
        {
            case DestinationKind.Email:
                if (string.IsNullOrWhiteSpace(c.SmtpHost)) return "Enter the mail server, like smtp.gmail.com.";
                if (c.SmtpHost.Trim().Contains(' ') || c.SmtpHost.Contains("://", StringComparison.Ordinal)) return "Enter only the mail server's name, like smtp.gmail.com.";
                if (c.SmtpPort is < 1 or > 65535) return "The port is a number from 1 to 65535.";
                if (c.SmtpPort == 465)
                    return "Port 465 starts TLS before anything else, which Gitberth's mail client doesn't do. Use port 587 with STARTTLS: every big provider has it.";
                if (string.IsNullOrWhiteSpace(c.SmtpUser) != string.IsNullOrWhiteSpace(c.SmtpPassword))
                    return string.IsNullOrWhiteSpace(c.SmtpUser) ? "Enter the user name for the password, or leave both empty." : "Enter the password for the user name, or leave both empty.";
                if (!MailAddressOk(c.From)) return "Enter the address the mail comes from, like gitberth@example.com.";
                var to = Addresses(c.To);
                if (to.Count == 0) return "Enter at least one address to send to.";
                if (to.FirstOrDefault(a => !MailAddressOk(a)) is { } bad) return $"{bad} isn't a mail address.";
                if (to.Count > 20) return "Send to at most 20 addresses.";
                return null;
            case DestinationKind.Discord:
                return UrlProblem(c.Url, httpsOnly: true, "Discord's webhook URL, from the channel's Integrations › Webhooks",
                    u => u.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.Ordinal) ? null
                        : "That isn't a Discord webhook URL: it has /api/webhooks/ in it. Copy it from the channel's Integrations › Webhooks.");
            case DestinationKind.Slack:
                return UrlProblem(c.Url, httpsOnly: true, "Slack's incoming webhook URL", _ => null);
            case DestinationKind.Ntfy:
                return UrlProblem(c.Url, httpsOnly: false, "the topic's URL, like https://ntfy.sh/your-topic",
                    u => u.AbsolutePath.Trim('/').Length == 0 ? "Add the topic to the URL: https://ntfy.sh/your-topic." : null);
            // [B6] Telegram (a bot and a chat), Gotify (a server and an application's token), Pushover (a user and an application).
            case DestinationKind.Telegram:
                if (string.IsNullOrWhiteSpace(c.Token)) return "Enter the bot's token, from @BotFather in Telegram.";
                if (!BotToken().IsMatch(c.Token.Trim())) return "That isn't a bot token: it looks like 123456789:AAE… (digits, a colon, then letters and digits).";
                if (string.IsNullOrWhiteSpace(c.ChatId)) return "Enter the chat's ID: a number (a group's starts with -), or a public channel's @name.";
                if (!ChatId().IsMatch(c.ChatId.Trim())) return "The chat's ID is a number (a group's starts with -), or a public channel's @name.";
                return null;
            case DestinationKind.Gotify:
                if (UrlProblem(c.Url, httpsOnly: false, "your Gotify server's address, like https://gotify.example.com",
                        u => u.Query.Length > 1 ? "Leave the token out of the address: put it in the Application token field." : null) is { } server)
                    return server;
                if (string.IsNullOrWhiteSpace(c.Token)) return "Enter the application's token, from Gotify's Apps page.";
                if (c.Token.Trim().Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)) || c.Token.Trim().Length > 200) return "That isn't an application token: copy it from Gotify's Apps page.";
                return null;
            case DestinationKind.Pushover:
                if (string.IsNullOrWhiteSpace(c.UserKey)) return "Enter your user key, from the top of Pushover's dashboard.";
                if (!PushoverKey().IsMatch(c.UserKey.Trim())) return "A Pushover user key is 30 letters and digits.";
                if (string.IsNullOrWhiteSpace(c.Token)) return "Enter the application's API token: make an application on Pushover's website for Gitberth.";
                if (!PushoverKey().IsMatch(c.Token.Trim())) return "A Pushover API token is 30 letters and digits.";
                return null;
            default:
                return UrlProblem(c.Url, httpsOnly: false, "the URL to POST to", _ => null);
        }
    }

    // [B6] A bot's token as @BotFather gives it (123456789:AAE…), a chat's ID or public @name, and Pushover's keys.
    [System.Text.RegularExpressions.GeneratedRegex(@"^\d{3,20}:[A-Za-z0-9_-]{20,100}$")]
    private static partial System.Text.RegularExpressions.Regex BotToken();

    [System.Text.RegularExpressions.GeneratedRegex(@"^(-?\d{1,20}|@[A-Za-z][A-Za-z0-9_]{3,31})$")]
    private static partial System.Text.RegularExpressions.Regex ChatId();

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9]{30}$")]
    private static partial System.Text.RegularExpressions.Regex PushoverKey();

    private static string? UrlProblem(string? url, bool httpsOnly, string what, Func<Uri, string?> more)
    {
        if (string.IsNullOrWhiteSpace(url)) return $"Enter {what}.";
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.Host.Length == 0)
            return $"Enter {what}, starting with https://.";
        if (httpsOnly && u.Scheme != "https") return "It starts with https://.";
        if (u.UserInfo.Length > 0) return "Leave the user name and password out of the URL; put a token in the Token field.";
        return more(u);
    }

    private static bool MailAddressOk(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            return new MailAddress(text.Trim()).Address.Contains('@');
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
