using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Gitberth.Notifications;

/// <summary>An HTTP request to make: what each web channel is sent, as data, so each format is tested on its own.</summary>
public sealed record HttpNotice(string Body, string ContentType, IReadOnlyList<KeyValuePair<string, string>> Headers);

/// <summary>A mail to send.</summary>
public sealed record MailNotice(string Subject, string Body);

/// <summary>A notice shaped for each channel: Discord's embed, Slack's message, ntfy's headers, a webhook's JSON, a mail.</summary>
public static class NotificationFormats
{
    public const string Sender = "Gitberth";

    /// <summary>Discord's limits: an embed's title and description.</summary>
    private const int DiscordTitle = 256, DiscordText = 4000;

    public static HttpNotice Discord(Notice n)
    {
        var embed = new JsonObject
        {
            ["title"] = Cut(n.Title, DiscordTitle),
            ["description"] = Cut(n.Text, DiscordText),
            ["color"] = n.Level switch { NoticeLevel.Good => 0x2EA043, NoticeLevel.Warning => 0xD29922, NoticeLevel.Critical => 0xDA3633, _ => 0x4C8DFF },
            ["timestamp"] = n.At.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["footer"] = new JsonObject { ["text"] = Sender },
        };
        if (n.Link is not null) embed["url"] = n.Link;
        var body = new JsonObject
        {
            ["username"] = Sender,
            ["embeds"] = new JsonArray(embed),
            // A notice never pings anyone, whatever an app's name or an error says.
            ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
        };
        return new HttpNotice(body.ToJsonString(), "application/json", []);
    }

    public static HttpNotice Slack(Notice n)
    {
        var text = $"{Icon(n.Level)} *{SlackEscape(n.Title)}*\n{SlackEscape(n.Text)}";
        if (n.Link is not null) text += $"\n<{n.Link}|Open in Gitberth>";
        var body = new JsonObject { ["text"] = text, ["unfurl_links"] = false, ["unfurl_media"] = false };
        return new HttpNotice(body.ToJsonString(), "application/json", []);
    }

    /// <summary>
    /// ntfy: the text as the body, the rest in headers (Title, Priority, Tags, Click). A header carries only ASCII, so a
    /// title with anything else (an app named "Café", a preview's "·") is sent RFC 2047-encoded, which ntfy reads.
    /// </summary>
    public static HttpNotice Ntfy(Notice n, string? token)
    {
        var headers = new List<KeyValuePair<string, string>>
        {
            new("Title", HeaderValue(n.Title)),
            new("Priority", n.Level switch { NoticeLevel.Critical => "4", NoticeLevel.Warning => "4", _ => "3" }),
            new("Tags", n.Level switch { NoticeLevel.Critical => "rotating_light", NoticeLevel.Warning => "warning", NoticeLevel.Good => "white_check_mark", _ => "information_source" }),
        };
        if (n.Link is not null) headers.Add(new("Click", n.Link));
        if (!string.IsNullOrWhiteSpace(token)) headers.Add(new("Authorization", $"Bearer {token.Trim()}"));
        return new HttpNotice(n.Text, "text/plain; charset=utf-8", headers);
    }

    /// <summary>A webhook: one JSON object with everything, for Home Assistant, n8n or a script of your own.</summary>
    public static HttpNotice Webhook(Notice n, string? token)
    {
        var body = new JsonObject
        {
            ["event"] = EventName(n.Event),
            ["level"] = n.Level.ToString().ToLowerInvariant(),
            ["title"] = n.Title,
            ["text"] = n.Text,
            ["url"] = n.Link,
            ["app"] = n.App.Length == 0 ? null : n.App,
            ["appId"] = n.AppId,
            ["container"] = n.Container,
            ["preview"] = n.Preview,
            ["deployment"] = n.DeploymentId,
            ["commit"] = n.Commit,
            ["trigger"] = n.Trigger,
            ["hook"] = n.Hook,
            ["address"] = n.Address,
            ["credential"] = n.Credential,
            ["expires"] = n.Expires?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["time"] = n.At.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        var headers = new List<KeyValuePair<string, string>> { new("X-Gitberth-Event", EventName(n.Event)) };
        if (!string.IsNullOrWhiteSpace(token)) headers.Add(new("Authorization", $"Bearer {token.Trim()}"));
        return new HttpNotice(body.ToJsonString(), "application/json", headers);
    }

    // ---- [B6] Telegram, Gotify and Pushover ----

    /// <summary>
    /// Telegram's sendMessage: the chat, and the notice as HTML (escaped, so an app's name or an error can't make a tag or a
    /// link), with its link last and no preview of it.
    /// </summary>
    public static HttpNotice Telegram(Notice n, string chatId)
    {
        var text = new StringBuilder();
        text.Append(TelegramIcon(n.Level)).Append(" <b>").Append(Html(Cut(OneLine(n.Title), 256))).Append("</b>\n").Append(Html(Cut(n.Text, 3500)));
        if (n.Link is not null) text.Append("\n<a href=\"").Append(Html(n.Link)).Append("\">Open in Gitberth</a>");
        var body = new JsonObject
        {
            ["chat_id"] = chatId.Trim(),
            ["text"] = text.ToString(),
            ["parse_mode"] = "HTML",
            ["link_preview_options"] = new JsonObject { ["is_disabled"] = true },
        };
        return new HttpNotice(body.ToJsonString(), "application/json", []);
    }

    /// <summary>Gotify's POST /message: the title, the text with its link, a priority from the level, and the link its phone app opens.</summary>
    public static HttpNotice Gotify(Notice n, string token)
    {
        var extras = new JsonObject { ["client::display"] = new JsonObject { ["contentType"] = "text/plain" } };
        if (n.Link is not null) extras["client::notification"] = new JsonObject { ["click"] = new JsonObject { ["url"] = n.Link } };
        var body = new JsonObject
        {
            ["title"] = Cut(OneLine(n.Title), 250),
            ["message"] = n.Link is null ? n.Text : $"{n.Text}\n\n{n.Link}",
            ["priority"] = GotifyPriority(n.Level),
            ["extras"] = extras,
        };
        return new HttpNotice(body.ToJsonString(), "application/json", [new("X-Gotify-Key", token.Trim())]);
    }

    /// <summary>Gotify's priority: 8 (it pops up) for a failure, 6 for a warning, 4 for news, 2 (quiet) for good news.</summary>
    public static int GotifyPriority(NoticeLevel level) => level switch
    {
        NoticeLevel.Critical => 8,
        NoticeLevel.Warning => 6,
        NoticeLevel.Good => 2,
        _ => 4,
    };

    /// <summary>
    /// Pushover's POST /1/messages.json, as a form: the application's token and the user's key (in the body, never the URL),
    /// the title, the text, a priority from the level, when it happened, and the link.
    /// </summary>
    public static HttpNotice Pushover(Notice n, string token, string user)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("token", token.Trim()),
            new("user", user.Trim()),
            new("title", Cut(OneLine(n.Title), 250)),
            new("message", Cut(n.Text.Trim().Length > 0 ? n.Text : n.Title, 1024)),
            new("priority", PushoverPriority(n.Level).ToString(CultureInfo.InvariantCulture)),
            new("timestamp", new DateTimeOffset(DateTime.SpecifyKind(n.At.ToUniversalTime(), DateTimeKind.Utc)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
        };
        if (n.Link is { Length: <= 512 } link)
        {
            fields.Add(new("url", link));
            fields.Add(new("url_title", "Open in Gitberth"));
        }
        var body = string.Join('&', fields.Select(f => $"{Uri.EscapeDataString(f.Key)}={Uri.EscapeDataString(f.Value)}"));
        return new HttpNotice(body, "application/x-www-form-urlencoded", []);
    }

    /// <summary>Pushover's priority: 1 (high, through quiet hours) for a failure, -1 (no sound) for good news, 0 otherwise.</summary>
    public static int PushoverPriority(NoticeLevel level) => level switch
    {
        NoticeLevel.Critical => 1,
        NoticeLevel.Good => -1,
        _ => 0,
    };

    private static string TelegramIcon(NoticeLevel level) => level switch
    {
        NoticeLevel.Good => "✅",
        NoticeLevel.Warning => "⚠️",
        NoticeLevel.Critical => "\U0001F6A8",
        _ => "ℹ️",
    };

    // Telegram's HTML takes &, < and > as markup, and " ends an attribute.
    private static string Html(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);

    public static MailNotice Mail(Notice n)
    {
        var body = new StringBuilder();
        body.AppendLine(n.Title).AppendLine().AppendLine(n.Text);
        if (n.Link is not null) body.AppendLine().AppendLine(n.Link);
        body.AppendLine().AppendLine("-- ")
            .AppendLine($"Sent by Gitberth on {n.At.ToUniversalTime().ToString("MMM d, yyyy HH:mm", CultureInfo.InvariantCulture)} UTC. Change what it sends in Settings › Notifications.");
        return new MailNotice($"[Gitberth] {OneLine(n.Title)}", body.ToString());
    }

    /// <summary>The event as a webhook names it: deploy.failed, container.crashed, uptime.down, …</summary>
    public static string EventName(NotifyEvent e) => e switch
    {
        NotifyEvent.DeployFailed => "deploy.failed",
        NotifyEvent.DeploySucceeded => "deploy.succeeded",
        NotifyEvent.Crashed => "container.crashed",
        NotifyEvent.Unhealthy => "container.unhealthy",
        NotifyEvent.Healthy => "container.healthy",
        NotifyEvent.Down => "uptime.down",
        NotifyEvent.BackUp => "uptime.up",
        NotifyEvent.CertificateExpiring => "certificate.expiring",
        NotifyEvent.DiskLow => "disk.low",
        NotifyEvent.DiskOk => "disk.ok",
        NotifyEvent.BroughtBack => "app.brought-back",
        NotifyEvent.GaveUp => "app.gave-up",
        NotifyEvent.TokenExpiring => "token.expiring",
        NotifyEvent.TokenRefused => "token.refused",
        // ---- builder A ----
        NotifyEvent.BackupFailed => "backup.failed",
        NotifyEvent.BackupOk => "backup.ok",
        NotifyEvent.UpdateAvailable => "update.available",
        NotifyEvent.GitberthUpdated => "gitberth.updated",
        NotifyEvent.GitberthUpdateFailed => "gitberth.update-failed",
        NotifyEvent.HighCpu => "resources.cpu-high",
        NotifyEvent.HighMemory => "resources.memory-high",
        NotifyEvent.ResourcesOk => "resources.ok",
        NotifyEvent.UnhealthyRestarted => "app.unhealthy-restarted",
        // [builder B, B2]
        NotifyEvent.JobFailed => "job.failed",
        NotifyEvent.JobOk => "job.ok",
        // [builder B, logs that last]
        NotifyEvent.LogDrainFailed => "logs.destination-failed",
        NotifyEvent.LogDrainOk => "logs.destination-ok",
        NotifyEvent.ErrorsAfterDeploy => "deploy.errors-jumped",
        _ => "test",
    };

    private static string Icon(NoticeLevel level) => level switch
    {
        NoticeLevel.Good => ":white_check_mark:",
        NoticeLevel.Warning => ":warning:",
        NoticeLevel.Critical => ":rotating_light:",
        _ => ":information_source:",
    };

    // Slack reads &, < and > as markup: escaped, so an app's name or an error can't make a link or a mention.
    private static string SlackEscape(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    internal static string HeaderValue(string text)
    {
        var line = OneLine(text);
        return line.All(c => c is >= ' ' and <= '~') ? line : $"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(line))}?=";
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
