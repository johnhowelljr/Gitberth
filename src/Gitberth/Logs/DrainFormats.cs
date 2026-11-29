using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Gitberth.Logs;

/// <summary>
/// The lines as each kind of destination takes them, as data, so each format is tested on its own: Loki's push API
/// (JSON, one stream per app, container and stream), syslog (RFC 5424: facility daemon, info for stdout and err for
/// stderr, as Docker's own syslog driver sends them), and a plain JSON array for any URL.
/// </summary>
public static class DrainFormats
{
    // Syslog's limits (RFC 5424): APP-NAME 48 characters, PROCID 128, HOSTNAME 255; a UDP message is kept to 8 KB.
    private const int AppNameMax = 48, ProcIdMax = 128, HostMax = 255;
    public const int UdpMax = 8192;

    /// <summary>
    /// Loki's push body: {"streams":[{"stream":{"app","container","stream"},"values":[["&lt;ns&gt;","line"],…]}]}, a stream
    /// per app, container and stdout or stderr, each one's lines oldest first.
    /// </summary>
    public static string Loki(IReadOnlyList<PendingLine> lines)
    {
        var streams = new JsonArray();
        foreach (var group in lines.GroupBy(l => (l.Source.App, l.Source.Container, l.Stream)))
        {
            var values = new JsonArray();
            foreach (var line in group.OrderBy(l => l.Time))
                values.Add(new JsonArray(Nanoseconds(line.Time), line.Text));
            streams.Add(new JsonObject
            {
                ["stream"] = new JsonObject
                {
                    ["app"] = group.Key.App,
                    ["container"] = group.Key.Container,
                    ["stream"] = StreamName(group.Key.Stream),
                },
                ["values"] = values,
            });
        }
        return new JsonObject { ["streams"] = streams }.ToJsonString();
    }

    /// <summary>Any URL's body: a JSON array of {time, app, container, stream, line}, oldest first.</summary>
    public static string Http(IReadOnlyList<PendingLine> lines)
    {
        var array = new JsonArray();
        foreach (var line in lines.OrderBy(l => l.Time))
            array.Add(new JsonObject
            {
                ["time"] = line.Time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture),
                ["app"] = line.Source.App,
                ["container"] = line.Source.Container,
                ["stream"] = StreamName(line.Stream),
                ["line"] = line.Text,
            });
        return array.ToJsonString();
    }

    /// <summary>
    /// One line as an RFC 5424 message: &lt;PRI&gt;1 TIMESTAMP HOSTNAME APP-NAME PROCID MSGID - MSG, with the app as APP-NAME,
    /// its container as PROCID and the stream as MSGID. Facility daemon (3): severity info (6) for stdout, err (3) for stderr.
    /// </summary>
    public static string Syslog(PendingLine line, string host)
    {
        var pri = 3 * 8 + (line.Stream == LogStreamKind.Stderr ? 3 : 6);
        var stamp = line.Time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
        return $"<{pri}>1 {stamp} {Field(host, HostMax)} {Field(line.Source.App, AppNameMax)} {Field(line.Source.Container, ProcIdMax)} {StreamName(line.Stream)} - {line.Text}";
    }

    /// <summary>
    /// A message as it goes on the wire: UDP, its bytes (kept to <see cref="UdpMax"/>, cut where a character starts); TCP
    /// and TLS, its length in bytes, a space, then the bytes (octet counting, RFC 6587 and RFC 5425).
    /// </summary>
    public static byte[] Frame(string message, SyslogTransport transport)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        if (transport == SyslogTransport.Udp)
        {
            if (bytes.Length <= UdpMax) return bytes;
            var cut = UdpMax;
            while (cut > 0 && (bytes[cut] & 0xC0) == 0x80) cut--;
            return bytes[..cut];
        }
        var prefix = Encoding.ASCII.GetBytes(bytes.Length.ToString(CultureInfo.InvariantCulture) + " ");
        return [.. prefix, .. bytes];
    }

    public static string StreamName(LogStreamKind stream) => stream switch
    {
        LogStreamKind.Stderr => "stderr",
        LogStreamKind.Marker => "gitberth",
        _ => "stdout",
    };

    // A header field: printable US-ASCII without spaces (anything else an '_'), at most max characters, "-" when empty.
    private static string Field(string text, int max)
    {
        var sb = new StringBuilder(Math.Min(text.Length, max));
        foreach (var c in text)
        {
            if (sb.Length == max) break;
            sb.Append(c is > ' ' and <= '~' ? c : '_');
        }
        return sb.Length == 0 ? "-" : sb.ToString();
    }

    private static string Nanoseconds(DateTime time) =>
        ((time.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks) * 100).ToString(CultureInfo.InvariantCulture);
}
