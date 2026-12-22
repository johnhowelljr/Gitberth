using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Gitberth.Notifications;

namespace Gitberth.Tests;

/// <summary>
/// Mail over TLS from the first byte (port 465): a mail server in the test that speaks TLS before anything else, with a
/// certificate made here. What it receives, and how each refusal is worded through NotificationSender.
/// </summary>
public sealed partial class ImplicitTlsSmtpTests
{
    private static readonly Notice Deploy = new(default, default, "Déployé : inkwell ✓", "inkwell is up on 10.1.1.80:3000.\nIt took 42 seconds.", null, "inkwell", null, new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc));

    private static Destination Mail(int port) => new()
    {
        Kind = DestinationKind.Email, Name = "Ops mail", SmtpHost = "localhost", SmtpPort = port, Security = SmtpSecurity.Tls,
        SmtpUser = "ada", SmtpPassword = "s3cret", From = "Gitberth <gitberth@example.com>", To = "ops@example.com, dev@example.com",
    };

    // Accepts the test's own certificate, as a trusted one would be.
    private static readonly SmtpMailer Trusting = new() { CheckTls = (_, _, _, _) => true };

    private static NotificationSender Sender(SmtpMailer mailer) => new(new ImageKit.NoHttp(), mailer);

    [Fact]
    public async Task A_mail_goes_over_TLS_from_the_first_byte()
    {
        await using var server = new FakeSmtps();

        await Sender(Trusting).SendAsync(Mail(server.Port), Deploy, CancellationToken.None);
        await server.Done;

        Assert.StartsWith("EHLO ", server.Commands[0]);
        Assert.Equal("\0ada\0s3cret", Encoding.UTF8.GetString(Convert.FromBase64String(server.Commands[1]["AUTH PLAIN ".Length..])));
        Assert.Equal(["MAIL FROM:<gitberth@example.com>", "RCPT TO:<ops@example.com>", "RCPT TO:<dev@example.com>", "DATA", "QUIT"], server.Commands.Skip(2));
        var expected = NotificationFormats.Mail(Deploy);
        var (headers, body) = Parse(server.Data);
        Assert.Equal(expected.Subject, headers["Subject"]);
        Assert.Equal("\"Gitberth\" <gitberth@example.com>", headers["From"]);
        Assert.Equal("<ops@example.com>, <dev@example.com>", headers["To"]);
        Assert.Equal("text/plain; charset=utf-8", headers["Content-Type"]);
        Assert.Equal(expected.Body.ReplaceLineEndings("\r\n"), body);
    }

    [Fact]
    public async Task A_refused_sign_in_is_said_as_one()
    {
        await using var server = new FakeSmtps { Answer = line => line.StartsWith("AUTH", StringComparison.Ordinal) ? "535 5.7.8 Username and Password not accepted" : null };

        var ex = await Assert.ThrowsAsync<NotifyException>(() => Sender(Trusting).SendAsync(Mail(server.Port), Deploy, CancellationToken.None));

        Assert.Equal("The mail server refused the sign-in or the connection: Authentication failed: 535 5.7.8 Username and Password not accepted.", ex.Message);
        Assert.False(ex.Transient);
    }

    [Fact]
    public async Task A_refused_address_is_named()
    {
        await using var server = new FakeSmtps { Answer = line => line == "RCPT TO:<dev@example.com>" ? "550 5.1.1 No such user" : null };

        var ex = await Assert.ThrowsAsync<NotifyException>(() => Sender(Trusting).SendAsync(Mail(server.Port), Deploy, CancellationToken.None));

        Assert.Equal("The mail server refused dev@example.com.", ex.Message);
    }

    [Fact]
    public async Task A_certificate_nobody_vouches_for_is_refused()
    {
        await using var server = new FakeSmtps();

        var ex = await Assert.ThrowsAsync<NotifyException>(() => Sender(new SmtpMailer()).SendAsync(Mail(server.Port), Deploy, CancellationToken.None));

        Assert.StartsWith("The mail server's TLS certificate isn't trusted:", ex.Message);
    }

    [Fact]
    public async Task A_port_that_waits_for_STARTTLS_says_so()
    {
        // Port 587's way: the server greets in plain text, waiting for STARTTLS.
        await using var server = new FakeSmtps(tls: false);

        var ex = await Assert.ThrowsAsync<NotifyException>(() => Sender(Trusting).SendAsync(Mail(server.Port), Deploy, CancellationToken.None));

        Assert.Equal($"The mail server said: TLS didn't start on port {server.Port}: it may want STARTTLS, usually on port 587.", ex.Message);
    }

    [Theory]
    [InlineData("Deploy failed: inkwell")]
    [InlineData("Déployé : inkwell ✓")]
    [InlineData("Ein sehr langer Betreff über einen fehlgeschlagenen Neustart von lanternworks-api, der weit über fünfundsiebzig Zeichen geht 🚀🚀")]
    public void A_header_is_sent_as_is_or_as_encoded_words_that_read_back_the_same(string subject)
    {
        var text = ImplicitTlsSmtp.HeaderText(subject);

        Assert.Equal(subject, Decode(text.Replace("\r\n ", "")));
        Assert.All(text.Split("\r\n "), word => Assert.True(word.Length <= 75, word));
        Assert.Equal(subject.All(c => c is >= ' ' and <= '~'), text == subject);
    }

    // The headers (folded lines joined, encoded words decoded) and the text after them, decoded from base64.
    private static (Dictionary<string, string> Headers, string Body) Parse(string data)
    {
        var split = data.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headers = new Dictionary<string, string>();
        foreach (var line in data[..split].Replace("\r\n ", "").Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            headers[line[..colon]] = Decode(line[(colon + 1)..].Trim());
        }
        var body = Encoding.UTF8.GetString(Convert.FromBase64String(data[(split + 4)..].Replace("\r\n", "")));
        return (headers, body);
    }

    private static string Decode(string text) =>
        Words().Replace(text, m => Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[1].Value)));

    [GeneratedRegex(@"=\?utf-8\?B\?([^?]*)\?=")]
    private static partial Regex Words();

    /// <summary>
    /// One mail session on 127.0.0.1, TLS from the first byte with a certificate made here (or plain, as on port 587):
    /// EHLO offers AUTH PLAIN LOGIN, and every command is answered as a willing server would, unless <see cref="Answer"/>
    /// has its own answer for it.
    /// </summary>
    private sealed class FakeSmtps : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _certificate = Certificate();

        public FakeSmtps(bool tls = true)
        {
            _listener.Start();
            Done = Task.Run(() => RunAsync(tls));
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public List<string> Commands { get; } = [];
        public string Data { get; private set; } = "";
        public Func<string, string?>? Answer { get; init; }
        public Task Done { get; }

        private async Task RunAsync(bool tls)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync();
                Stream stream = client.GetStream();
                if (tls)
                {
                    var secured = new SslStream(stream);
                    await secured.AuthenticateAsServerAsync(_certificate);
                    stream = secured;
                }
                using var reader = new StreamReader(stream, new UTF8Encoding(false));
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                await writer.WriteLineAsync("220 mail.example.com ESMTP");
                while (await reader.ReadLineAsync() is { } line)
                {
                    Commands.Add(line);
                    if (line.StartsWith("EHLO ", StringComparison.Ordinal)) await writer.WriteAsync("250-mail.example.com\r\n250-AUTH PLAIN LOGIN\r\n250 SIZE 10240000\r\n");
                    else if (Answer?.Invoke(line) is { } own) await writer.WriteLineAsync(own);
                    else if (line.StartsWith("AUTH ", StringComparison.Ordinal)) await writer.WriteLineAsync("235 2.7.0 Accepted");
                    else if (line == "DATA")
                    {
                        await writer.WriteLineAsync("354 End data with <CR><LF>.<CR><LF>");
                        var data = new StringBuilder();
                        while (await reader.ReadLineAsync() is { } part && part != ".") data.Append(part.StartsWith("..", StringComparison.Ordinal) ? part[1..] : part).Append("\r\n");
                        Data = data.ToString();
                        await writer.WriteLineAsync("250 2.0.0 Queued");
                    }
                    else if (line == "QUIT")
                    {
                        await writer.WriteLineAsync("221 2.0.0 Bye");
                        break;
                    }
                    else await writer.WriteLineAsync("250 2.1.0 OK");
                }
            }
            catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or ObjectDisposedException or SocketException)
            {
                // The client went away mid-session: what these tests are about is on its side.
            }
        }

        private static X509Certificate2 Certificate()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            // The session ends when the client hangs up; a wait on it, bounded, never a fixed sleep.
            try { await Done.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
            _certificate.Dispose();
        }
    }
}
