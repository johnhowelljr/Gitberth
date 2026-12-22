using System.Globalization;
using System.Net.Mail;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace Gitberth.Notifications;

/// <summary>
/// Mail over TLS from the first byte: port 465, "implicit TLS" (RFC 8314), which .NET's SmtpClient doesn't do. A small SMTP
/// client (RFC 5321) over an SslStream: EHLO, AUTH PLAIN or LOGIN, MAIL FROM, RCPT TO, DATA. The certificate is checked like
/// any other. It fails the way SmtpClient does (SmtpException, SmtpFailedRecipientException, AuthenticationException), so
/// <see cref="NotificationSender"/> words both alike.
/// </summary>
internal sealed class ImplicitTlsSmtp(string host, int port, TimeSpan timeout, RemoteCertificateValidationCallback? validate = null)
{
    public async Task SendAsync(MailAddress from, IReadOnlyList<MailAddress> to, string subject, string body, string? user, string? password, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var token = limit.Token;
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, token);
            await using var tls = new SslStream(tcp.GetStream(), false);
            try
            {
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host, RemoteCertificateValidationCallback = validate }, token);
            }
            catch (Exception ex) when (ex is IOException || (ex is AuthenticationException && !ex.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase)))
            {
                // Not a certificate it refused: TLS never started, as on a port that wants STARTTLS first.
                throw new SmtpException($"TLS didn't start on port {port}: it may want STARTTLS, usually on port 587.");
            }
            var session = new Session(tls);
            await session.ExpectAsync(220, token);
            var hello = await session.CommandAsync("EHLO " + HelloName(), 250, token);
            if (!string.IsNullOrWhiteSpace(user)) await SignInAsync(session, hello, user, password ?? "", token);
            await session.CommandAsync($"MAIL FROM:<{from.Address}>", 250, token);
            foreach (var rcpt in to)
            {
                var reply = await session.SendAsync($"RCPT TO:<{rcpt.Address}>", token);
                if (reply.Code is not (250 or 251)) throw new SmtpFailedRecipientException((SmtpStatusCode)reply.Code, rcpt.Address, reply.Line);
            }
            await session.CommandAsync("DATA", 354, token);
            await session.WriteDataAsync(Message(from, to, subject, body, DateTimeOffset.UtcNow), token);
            await session.ExpectAsync(250, token);
            // The mail is taken; QUIT's answer doesn't matter.
            try { await session.SendAsync("QUIT", token); } catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SmtpException("Failure sending mail.", new IOException($"no answer within {timeout.TotalSeconds:0} seconds"));
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            throw new SmtpException("Failure sending mail.", ex);
        }
    }

    // AUTH PLAIN when the server offers it (or names nothing), else AUTH LOGIN.
    private static async Task SignInAsync(Session session, Reply hello, string user, string password, CancellationToken ct)
    {
        var offered = hello.Text.Split('\n')
            .Where(l => l.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase))
            .SelectMany(l => l[4..].Trim(' ', '=').Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Select(m => m.ToUpperInvariant()).ToHashSet();
        Reply reply;
        if (offered.Contains("PLAIN") || !offered.Contains("LOGIN"))
            reply = await session.SendAsync("AUTH PLAIN " + Base64($"\0{user}\0{password}"), ct);
        else
        {
            reply = await session.SendAsync("AUTH LOGIN", ct);
            if (reply.Code == 334) reply = await session.SendAsync(Base64(user), ct);
            if (reply.Code == 334) reply = await session.SendAsync(Base64(password), ct);
        }
        // "Authentication" in the message: NotificationSender says the sign-in was refused.
        if (reply.Code != 235) throw new SmtpException((SmtpStatusCode)reply.Code, $"Authentication failed: {reply.Line}");
    }

    /// <summary>The mail as sent after DATA (before dot-stuffing): headers, then the text in base64, lines ending CRLF.</summary>
    internal static string Message(MailAddress from, IReadOnlyList<MailAddress> to, string subject, string body, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        sb.Append("From: ").Append(Address(from)).Append("\r\n");
        sb.Append("To: ").Append(string.Join(", ", to.Select(Address))).Append("\r\n");
        sb.Append("Subject: ").Append(HeaderText(subject)).Append("\r\n");
        sb.Append("Date: ").Append(now.ToUniversalTime().ToString("ddd, dd MMM yyyy HH:mm:ss '+0000'", CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Message-ID: <").Append(Guid.NewGuid().ToString("N")).Append('@').Append(from.Host).Append(">\r\n");
        sb.Append("MIME-Version: 1.0\r\n");
        sb.Append("Content-Type: text/plain; charset=utf-8\r\n");
        sb.Append("Content-Transfer-Encoding: base64\r\n\r\n");
        var text = Convert.ToBase64String(Encoding.UTF8.GetBytes(body.ReplaceLineEndings("\r\n")));
        for (var i = 0; i < text.Length; i += 76) sb.Append(text, i, Math.Min(76, text.Length - i)).Append("\r\n");
        return sb.ToString();
    }

    private static string Address(MailAddress a) => string.IsNullOrEmpty(a.DisplayName) ? $"<{a.Address}>"
        : IsPlain(a.DisplayName) ? $"\"{a.DisplayName.Replace("\\", "\\\\").Replace("\"", "\\\"")}\" <{a.Address}>"
        : $"{EncodedWords(a.DisplayName)} <{a.Address}>";

    /// <summary>A header's text as is when it's printable ASCII, else as RFC 2047 encoded words, folded.</summary>
    internal static string HeaderText(string text) => IsPlain(text) ? text : EncodedWords(text);

    private static bool IsPlain(string text) => text.All(c => c is >= ' ' and <= '~');

    // =?utf-8?B?…?= words of at most 45 bytes each (75 characters with the wrapping), never splitting a character.
    private static string EncodedWords(string text)
    {
        var words = new List<string>();
        var chunk = new StringBuilder();
        var bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var size = rune.Utf8SequenceLength;
            if (bytes + size > 45 && chunk.Length > 0)
            {
                words.Add(Word(chunk.ToString()));
                chunk.Clear();
                bytes = 0;
            }
            chunk.Append(rune.ToString());
            bytes += size;
        }
        if (chunk.Length > 0) words.Add(Word(chunk.ToString()));
        return string.Join("\r\n ", words);

        static string Word(string part) => "=?utf-8?B?" + Base64(part) + "?=";
    }

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    // What EHLO says this is: the machine's name when it's a plain host name, else localhost.
    private static string HelloName()
    {
        var name = System.Net.Dns.GetHostName();
        return name.Length is > 0 and <= 63 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.') ? name : "localhost";
    }

    private sealed record Reply(int Code, string Text)
    {
        /// <summary>The reply on one line, for messages: "535 5.7.8 Username and Password not accepted".</summary>
        public string Line => $"{Code} {Text.Replace('\n', ' ')}".Trim();
    }

    private sealed class Session(Stream stream)
    {
        private readonly StreamReader _reader = new(stream, new UTF8Encoding(false), false, 4096, leaveOpen: true);

        public async Task<Reply> SendAsync(string line, CancellationToken ct)
        {
            await WriteAsync(line + "\r\n", ct);
            return await ReadAsync(ct);
        }

        public async Task<Reply> CommandAsync(string line, int expected, CancellationToken ct)
        {
            var reply = await SendAsync(line, ct);
            return reply.Code == expected ? reply : throw new SmtpException((SmtpStatusCode)reply.Code, reply.Line);
        }

        public async Task ExpectAsync(int expected, CancellationToken ct)
        {
            var reply = await ReadAsync(ct);
            if (reply.Code != expected) throw new SmtpException((SmtpStatusCode)reply.Code, reply.Line);
        }

        // The message with every line that starts with a dot doubled (RFC 5321 4.5.2), then the lone dot that ends it.
        public Task WriteDataAsync(string message, CancellationToken ct)
        {
            var sb = new StringBuilder();
            foreach (var line in message.TrimEnd('\r', '\n').Split("\r\n"))
                sb.Append(line.StartsWith('.') ? "." : "").Append(line).Append("\r\n");
            sb.Append(".\r\n");
            return WriteAsync(sb.ToString(), ct);
        }

        private async Task WriteAsync(string text, CancellationToken ct)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
            await stream.FlushAsync(ct);
        }

        // One reply: its lines up to the one without a dash after the code ("250-…" goes on, "250 …" ends it).
        private async Task<Reply> ReadAsync(CancellationToken ct)
        {
            var text = new StringBuilder();
            while (true)
            {
                var line = await _reader.ReadLineAsync(ct) ?? throw new IOException("the mail server closed the connection");
                if (line.Length < 3 || !int.TryParse(line.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var code))
                    throw new IOException($"the mail server answered something that isn't SMTP: {line}");
                if (text.Length > 0) text.Append('\n');
                if (line.Length > 4) text.Append(line, 4, line.Length - 4);
                if (line.Length == 3 || line[3] != '-') return new Reply(code, text.ToString());
            }
        }
    }
}
