using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Text;

namespace Gitberth.Notifications;

/// <summary>Sends a mail through a mail server. An interface so tests don't need one.</summary>
public interface IMailer
{
    Task SendAsync(Destination channel, MailNotice mail, CancellationToken ct);
}

/// <summary>
/// .NET's mail client for plain and STARTTLS (port 587), and <see cref="ImplicitTlsSmtp"/> for TLS from the first byte
/// (port 465); the certificate is checked like any other.
/// </summary>
public sealed class SmtpMailer : IMailer
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>Tests only: how a port-465 server's certificate is checked (null: like any other).</summary>
    internal System.Net.Security.RemoteCertificateValidationCallback? CheckTls { get; init; }

    public async Task SendAsync(Destination channel, MailNotice mail, CancellationToken ct)
    {
        if (channel.Security == SmtpSecurity.Tls)
        {
            var to = DestinationText.Addresses(channel.To).Select(a => new MailAddress(a)).ToList();
            await new ImplicitTlsSmtp(channel.SmtpHost!, channel.SmtpPort, Timeout, CheckTls)
                .SendAsync(new MailAddress(channel.From!), to, mail.Subject, mail.Body, channel.SmtpUser, channel.SmtpPassword, ct);
            return;
        }
        // SmtpClient is what .NET has without another dependency; it does STARTTLS and sign-in, which is all this needs.
        using var client = new SmtpClient(channel.SmtpHost, channel.SmtpPort)
        {
            EnableSsl = channel.Security == SmtpSecurity.StartTls,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = (int)Timeout.TotalMilliseconds,
        };
        if (!string.IsNullOrWhiteSpace(channel.SmtpUser)) client.Credentials = new NetworkCredential(channel.SmtpUser, channel.SmtpPassword);
        using var message = new MailMessage { From = new MailAddress(channel.From!), Subject = mail.Subject, Body = mail.Body, BodyEncoding = Encoding.UTF8, SubjectEncoding = Encoding.UTF8 };
        foreach (var to in DestinationText.Addresses(channel.To)) message.To.Add(to);
        await client.SendMailAsync(message, ct);
    }
}

/// <summary>Why a delivery failed, in words for Settings: never the channel's URL, which is its key.</summary>
public sealed class NotifyException(string message, bool transient) : Exception(message)
{
    /// <summary>Worth trying again in a moment: the service was busy, down or slow, not refusing.</summary>
    public bool Transient { get; } = transient;
}

/// <summary>Delivers one notice to one channel.</summary>
public sealed class NotificationSender(IHttpClientFactory http, IMailer mailer)
{
    public const string ClientName = "notify";

    /// <summary>[B6] Telegram's Bot API: a bot's sendMessage is at /bot&lt;token&gt;/sendMessage.</summary>
    public const string TelegramApi = "https://api.telegram.org";

    /// <summary>[B6] Pushover's messages API.</summary>
    public const string PushoverApi = "https://api.pushover.net/1/messages.json";

    /// <summary>[B6] Where a Gotify server takes a message: its address with /message.</summary>
    internal static string GotifyMessages(string server) => server.Trim().TrimEnd('/') + "/message";

    public async Task SendAsync(Destination channel, Notice notice, CancellationToken ct)
    {
        if (channel.Kind == DestinationKind.Email)
        {
            await SendMailAsync(channel, notice, ct);
            return;
        }
        var request = channel.Kind switch
        {
            DestinationKind.Discord => NotificationFormats.Discord(notice),
            DestinationKind.Slack => NotificationFormats.Slack(notice),
            DestinationKind.Ntfy => NotificationFormats.Ntfy(notice, channel.Token),
            // [B6]
            DestinationKind.Telegram => NotificationFormats.Telegram(notice, channel.ChatId ?? ""),
            DestinationKind.Gotify => NotificationFormats.Gotify(notice, channel.Token ?? ""),
            DestinationKind.Pushover => NotificationFormats.Pushover(notice, channel.Token ?? "", channel.UserKey ?? ""),
            _ => NotificationFormats.Webhook(notice, channel.Token),
        };
        // A bot's token is in Telegram's path: the URL is never said, logged or shown.
        var url = channel.Kind switch
        {
            DestinationKind.Telegram => $"{TelegramApi}/bot{channel.Token?.Trim()}/sendMessage",
            DestinationKind.Gotify => GotifyMessages(channel.Url),
            DestinationKind.Pushover => PushoverApi,
            _ => channel.Url,
        };
        var who = channel.Kind == DestinationKind.Webhook ? "The webhook" : DestinationText.KindName(channel.Kind);
        using var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(request.Body, Encoding.UTF8) };
        message.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(request.ContentType);
        foreach (var (name, value) in request.Headers) message.Headers.TryAddWithoutValidation(name, value);
        HttpResponseMessage response;
        try
        {
            response = await http.CreateClient(ClientName).SendAsync(message, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new NotifyException($"{who} didn't answer in time.", transient: true);
        }
        catch (HttpRequestException ex)
        {
            throw new NotifyException($"{who} couldn't be reached: {Reason(ex)}", transient: true);
        }
        using (response)
        {
            if (response.IsSuccessStatusCode) return;
            var code = (int)response.StatusCode;
            // [B6] Telegram, Gotify and Pushover say why in their answer.
            if (channel.Kind is DestinationKind.Telegram or DestinationKind.Gotify or DestinationKind.Pushover)
                throw Refusal(channel, code, await ReasonAsync(response, channel, ct));
            throw code switch
            {
                401 or 403 => new NotifyException($"{who} refused it ({code}): {(channel.Kind is DestinationKind.Ntfy or DestinationKind.Webhook ? "check the token" : "the webhook was deleted or its URL is wrong")}.", false),
                404 => new NotifyException($"{who} says the URL doesn't exist (404): " + (channel.Kind is DestinationKind.Discord or DestinationKind.Slack
                    ? "the webhook was deleted, or the URL is wrong." : "check the URL."), false),
                429 => new NotifyException($"{who} says too many messages were sent (429). It's tried again in a moment.", true),
                >= 500 => new NotifyException($"{who} had a problem ({code}). It's tried again in a moment.", true),
                _ => new NotifyException($"{who} didn't take it ({code} {response.ReasonPhrase}).", false),
            };
        }
    }

    // ---- [B6] What Telegram, Gotify and Pushover say when they refuse ----

    /// <summary>A refusal of Telegram, Gotify or Pushover in words: what they said, and what to check. Never a token.</summary>
    internal static NotifyException Refusal(Destination channel, int code, string? said)
    {
        var why = said is { Length: > 0 } ? $": {said}" : "";
        return channel.Kind switch
        {
            DestinationKind.Telegram => code switch
            {
                401 => new NotifyException("Telegram refused the bot's token (401): copy it again from @BotFather.", false),
                403 => new NotifyException($"Telegram refused it (403){why}. Send the bot /start, or add it to the group or channel.", false),
                404 => new NotifyException("Telegram doesn't know that bot (404): check its token.", false),
                400 when said?.Contains("chat not found", StringComparison.OrdinalIgnoreCase) == true =>
                    new NotifyException("Telegram didn't take it (400): chat not found. Check the chat's ID, and that the bot is in the chat.", false),
                429 => new NotifyException("Telegram says too many messages were sent (429). It's tried again in a moment.", true),
                >= 500 => new NotifyException($"Telegram had a problem ({code}). It's tried again in a moment.", true),
                _ => new NotifyException($"Telegram didn't take it ({code}){why}.", false),
            },
            DestinationKind.Gotify => code switch
            {
                401 or 403 => new NotifyException($"Gotify refused the application's token ({code}): copy it again from Gotify's Apps page.", false),
                404 => new NotifyException("Gotify says the address doesn't exist (404): check the server's address.", false),
                429 => new NotifyException("Gotify says too many messages were sent (429). It's tried again in a moment.", true),
                >= 500 => new NotifyException($"Gotify had a problem ({code}). It's tried again in a moment.", true),
                _ => new NotifyException($"Gotify didn't take it ({code}){why}.", false),
            },
            _ => code switch
            {
                401 or 403 => new NotifyException($"Pushover refused it ({code}){why}. Check the API token and the user key.", false),
                // Pushover's 429 is a month's messages used up: trying again doesn't help until the next month.
                429 => new NotifyException("Pushover says this application has sent all its messages for the month (429).", false),
                >= 500 => new NotifyException($"Pushover had a problem ({code}). It's tried again in a moment.", true),
                _ => new NotifyException($"Pushover didn't take it ({code}){why}.", false),
            },
        };
    }

    // What the service said, from its answer: Telegram's description, Gotify's errorDescription, Pushover's errors. One short
    // line, with the destination's token and key taken out should a service ever repeat one.
    private static async Task<string?> ReasonAsync(HttpResponseMessage response, Destination channel, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if (text.Length > 8192) text = text[..8192];
            using var json = System.Text.Json.JsonDocument.Parse(text);
            var root = json.RootElement;
            string? said = channel.Kind switch
            {
                DestinationKind.Telegram => root.TryGetProperty("description", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.String ? d.GetString() : null,
                DestinationKind.Gotify => root.TryGetProperty("errorDescription", out var g) && g.ValueKind == System.Text.Json.JsonValueKind.String ? g.GetString()
                    : root.TryGetProperty("error", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.String ? e.GetString() : null,
                _ => root.TryGetProperty("errors", out var list) && list.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? string.Join("; ", list.EnumerateArray().Where(x => x.ValueKind == System.Text.Json.JsonValueKind.String).Select(x => x.GetString())) : null,
            };
            if (string.IsNullOrWhiteSpace(said)) return null;
            // Telegram says "Bad Request: chat not found", "Forbidden: bot was blocked by the user".
            var line = string.Join(' ', said.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            if (channel.Kind == DestinationKind.Telegram && line.IndexOf(": ", StringComparison.Ordinal) is var colon and > 0 and < 20) line = line[(colon + 2)..];
            foreach (var secret in new[] { channel.Token, channel.UserKey })
                if (secret is { Length: >= 4 }) line = line.Replace(secret.Trim(), Security.Masking.Mask, StringComparison.Ordinal);
            line = line.TrimEnd('.');
            return line.Length > 200 ? line[..200] + "…" : line;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or HttpRequestException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task SendMailAsync(Destination channel, Notice notice, CancellationToken ct)
    {
        try
        {
            await mailer.SendAsync(channel, NotificationFormats.Mail(notice), ct);
        }
        catch (SmtpFailedRecipientsException ex)
        {
            throw new NotifyException($"The mail server refused {string.Join(", ", ex.InnerExceptions.Select(e => e.FailedRecipient))}.", false);
        }
        catch (SmtpFailedRecipientException ex)
        {
            throw new NotifyException($"The mail server refused {ex.FailedRecipient}.", false);
        }
        catch (SmtpException ex) when (ex.StatusCode is SmtpStatusCode.ClientNotPermitted or SmtpStatusCode.MustIssueStartTlsFirst or SmtpStatusCode.CommandNotImplemented
                                           || ex.Message.Contains("authentication", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotifyException($"The mail server refused the sign-in or the connection: {Plain(ex)}", false);
        }
        catch (SmtpException ex) when (ex.InnerException is IOException or SocketException or WebException)
        {
            throw new NotifyException($"The mail server {channel.SmtpHost} couldn't be reached on port {channel.SmtpPort}: {Plain(ex.InnerException!)}", true);
        }
        catch (SmtpException ex)
        {
            throw new NotifyException($"The mail server said: {Plain(ex)}", ex.StatusCode is SmtpStatusCode.ServiceNotAvailable or SmtpStatusCode.MailboxBusy or SmtpStatusCode.InsufficientStorage);
        }
        catch (System.Security.Authentication.AuthenticationException ex)
        {
            throw new NotifyException($"The mail server's TLS certificate isn't trusted: {Plain(ex)}", false);
        }
        catch (InvalidOperationException ex)
        {
            throw new NotifyException($"The mail couldn't be sent: {Plain(ex)}", false);
        }
    }

    private static string Reason(HttpRequestException ex) => ex.InnerException switch
    {
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } => "its name isn't known (DNS).",
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "nothing answers there.",
        System.Security.Authentication.AuthenticationException => "its TLS certificate isn't trusted.",
        { } inner => Plain(inner),
        _ => Plain(ex),
    };

    private static string Plain(Exception ex) => ex.Message.TrimEnd('.') + ".";
}
