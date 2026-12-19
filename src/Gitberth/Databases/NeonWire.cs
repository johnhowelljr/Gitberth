using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Gitberth.Databases;

/// <summary>One message of Postgres's wire protocol (version 3): its type and its body, without the type and the length.</summary>
internal sealed record PgMessage(byte Type, byte[] Body)
{
    /// <summary>The message as it goes over the wire: type, length (itself included), body.</summary>
    public byte[] Bytes() => PgWire.Message(Type, Body);
}

/// <summary>
/// A Postgres error as its ErrorResponse gives it, field by field (S, V, C, M, D, H, P, p, q, W, s, t, c, d, n, F, L, R):
/// what the Neon stand-in hands on, in Neon's own words for them.
/// </summary>
internal sealed record PgError(IReadOnlyDictionary<char, string> Fields)
{
    public string? this[char code] => Fields.GetValueOrDefault(code);

    public string Message => this['M'] ?? "Postgres refused it.";

    /// <summary>The SQLSTATE: 28P01 for a wrong password, 42P01 for a table that isn't there.</summary>
    public string Code => this['C'] ?? "";

    /// <summary>An error made here, not by Postgres, in its shape (severity ERROR).</summary>
    public static PgError Of(string message, string code = "08006") => new(new Dictionary<char, string> { ['S'] = "ERROR", ['V'] = "ERROR", ['C'] = code, ['M'] = message });
}

/// <summary>A column of a result, as RowDescription gives it.</summary>
internal sealed record PgField(string Name, uint TableId, short ColumnId, uint TypeId, short TypeSize, int TypeModifier, short Format);

/// <summary>What went wrong talking to Postgres that isn't an error of Postgres's own: a broken or cut-off conversation.</summary>
internal sealed class PgProtocolException(string message) : Exception(message);

/// <summary>A message as it is in the reader's buffer: good until the reader's next read. Skipped: too long to keep, and read past.</summary>
internal readonly record struct PgView(byte Type, ReadOnlyMemory<byte> Body, bool Skipped);

/// <summary>
/// Reads Postgres's wire protocol from a stream, a message at a time, keeping what it read past the last one: a relay hands
/// that on before it pipes the rest as it comes.
/// </summary>
internal sealed class PgReader(Stream stream, int maxMessage = PgWire.MaxMessage)
{
    private byte[] _buffer = new byte[16 * 1024];
    private int _start, _end;

    /// <summary>Bytes read from the stream that no message has taken yet.</summary>
    public ReadOnlyMemory<byte> Unread => _buffer.AsMemory(_start, _end - _start);

    /// <summary>The next typed message; null at the end of the stream before its first byte.</summary>
    public async ValueTask<PgMessage?> ReadAsync(CancellationToken ct)
    {
        if (!await FillAsync(5, ct)) return null;
        var type = _buffer[_start];
        var length = BinaryPrimitives.ReadInt32BigEndian(_buffer.AsSpan(_start + 1, 4));
        if (length < 4 || length > maxMessage) throw new PgProtocolException($"a message of {length.ToString(CultureInfo.InvariantCulture)} bytes isn't one Postgres sends");
        if (!await FillAsync(1 + length, ct)) throw new PgProtocolException("the connection ended in the middle of a message");
        var body = _buffer.AsSpan(_start + 5, length - 4).ToArray();
        _start += 1 + length;
        return new PgMessage(type, body);
    }

    /// <summary>
    /// The next typed message without copying it: its body is the reader's own buffer, good until the next read. One whose body
    /// is longer than <paramref name="keepUpTo"/> isn't kept at all: its bytes are read past as they come, and it's given back
    /// <see cref="PgView.Skipped"/>, empty. Null at the end of the stream before its first byte.
    /// </summary>
    public ValueTask<PgView?> ReadViewAsync(int keepUpTo, CancellationToken ct)
    {
        // A message already whole in the buffer (most of an answer's rows) is taken as it is: nothing to wait for, nothing
        // allocated for it.
        if (_end - _start >= 5)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(_buffer.AsSpan(_start + 1, 4));
            if (length >= 4 && length - 4 <= keepUpTo && _end - _start >= 1 + length)
            {
                var view = new PgView(_buffer[_start], _buffer.AsMemory(_start + 5, length - 4), false);
                _start += 1 + length;
                return new ValueTask<PgView?>(view);
            }
        }
        return ReadViewWaitingAsync(keepUpTo, ct);
    }

    // ReadViewAsync for a message that isn't whole in the buffer yet, or is too long to keep.
    private async ValueTask<PgView?> ReadViewWaitingAsync(int keepUpTo, CancellationToken ct)
    {
        if (!await FillAsync(5, ct)) return null;
        var type = _buffer[_start];
        var length = BinaryPrimitives.ReadInt32BigEndian(_buffer.AsSpan(_start + 1, 4));
        if (length < 4) throw new PgProtocolException($"a message of {length.ToString(CultureInfo.InvariantCulture)} bytes isn't one Postgres sends");
        if (length - 4 > keepUpTo)
        {
            // Read past it, a buffer at a time: none of it is kept.
            var left = 1L + length;
            var buffered = _end - _start;
            if (buffered >= left)
            {
                _start += (int)left;
                return new PgView(type, ReadOnlyMemory<byte>.Empty, true);
            }
            left -= buffered;
            _start = _end = 0;
            while (left > 0)
            {
                var read = await stream.ReadAsync(_buffer.AsMemory(0, (int)Math.Min(_buffer.Length, left)), ct);
                if (read == 0) throw new PgProtocolException("the connection ended in the middle of a message");
                left -= read;
            }
            return new PgView(type, ReadOnlyMemory<byte>.Empty, true);
        }
        if (!await FillAsync(1 + length, ct)) throw new PgProtocolException("the connection ended in the middle of a message");
        var body = _buffer.AsMemory(_start + 5, length - 4);
        _start += 1 + length;
        return new PgView(type, body, false);
    }

    /// <summary>
    /// The first packet of a connection, which has no type: its length-prefixed body (protocol version or request code, then
    /// the rest); null at the end of the stream before its first byte.
    /// </summary>
    public async ValueTask<byte[]?> ReadStartupAsync(CancellationToken ct)
    {
        if (!await FillAsync(4, ct)) return null;
        var length = BinaryPrimitives.ReadInt32BigEndian(_buffer.AsSpan(_start, 4));
        if (length < 8 || length > PgWire.MaxStartup) throw new PgProtocolException($"a startup packet of {length.ToString(CultureInfo.InvariantCulture)} bytes isn't one");
        if (!await FillAsync(length, ct)) throw new PgProtocolException("the connection ended in the middle of its startup packet");
        var body = _buffer.AsSpan(_start + 4, length - 4).ToArray();
        _start += length;
        return body;
    }

    // At least n bytes buffered from _start; false when the stream ended with none of them buffered.
    private async ValueTask<bool> FillAsync(int n, CancellationToken ct)
    {
        while (_end - _start < n)
        {
            if (_start > 0 && (_buffer.Length - _start < n || _start == _end))
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            if (_buffer.Length < n) Array.Resize(ref _buffer, Math.Max(n, _buffer.Length * 2));
            var read = await stream.ReadAsync(_buffer.AsMemory(_end), ct);
            if (read == 0)
            {
                if (_end - _start == 0) return false;
                throw new PgProtocolException("the connection ended in the middle of a message");
            }
            _end += read;
        }
        return true;
    }
}

/// <summary>
/// Postgres's wire protocol (version 3), as much of it as the Neon stand-in speaks: the startup packet and its special
/// requests, the messages of a sign-in, an extended query in text (Parse, Bind, Describe, Execute, Sync), a simple query,
/// and the answers it reads (RowDescription, DataRow, CommandComplete, ErrorResponse). Pure.
/// </summary>
internal static class PgWire
{
    /// <summary>Protocol 3.0, what every client the stand-in serves asks for.</summary>
    public const int Protocol3 = 196608;

    public const int SslRequest = 80877103;
    public const int GssEncRequest = 80877104;
    public const int CancelRequest = 80877102;

    /// <summary>The largest startup packet Postgres takes (MAX_STARTUP_PACKET_LENGTH).</summary>
    public const int MaxStartup = 10_000;

    /// <summary>The largest message read whole (a DataRow of a query over HTTP): beyond Neon's own 10 MiB answer.</summary>
    public const int MaxMessage = 64 * 1024 * 1024;

    // ---- Writing ----

    /// <summary>type, length (itself included), body.</summary>
    public static byte[] Message(byte type, ReadOnlySpan<byte> body)
    {
        var bytes = new byte[5 + body.Length];
        bytes[0] = type;
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(1), 4 + body.Length);
        body.CopyTo(bytes.AsSpan(5));
        return bytes;
    }

    /// <summary>The startup packet: protocol version, then each parameter's name and value, then a closing NUL.</summary>
    public static byte[] Startup(int version, IEnumerable<KeyValuePair<string, string>> parameters)
    {
        var body = new List<byte>(256);
        Int32(body, version);
        foreach (var (key, value) in parameters)
        {
            CString(body, key);
            CString(body, value);
        }
        body.Add(0);
        var bytes = new byte[4 + body.Count];
        BinaryPrimitives.WriteInt32BigEndian(bytes, bytes.Length);
        body.CopyTo(bytes, 4);
        return bytes;
    }

    /// <summary>AuthenticationCleartextPassword: what the stand-in asks a WebSocket client for, as Neon's proxy does.</summary>
    public static byte[] AskCleartext() => Message((byte)'R', [0, 0, 0, 3]);

    /// <summary>AuthenticationOk.</summary>
    public static byte[] AuthenticationOk() => Message((byte)'R', [0, 0, 0, 0]);

    /// <summary>A PasswordMessage with the password as it is (cleartext), or an md5 answer.</summary>
    public static byte[] Password(string password)
    {
        var body = new List<byte>();
        CString(body, password);
        return Message((byte)'p', body.ToArray());
    }

    /// <summary>The md5 answer to AuthenticationMD5Password: "md5" + md5(md5(password + user) + salt), in hex.</summary>
    public static string Md5Answer(string user, string password, ReadOnlySpan<byte> salt)
    {
        var inner = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(password + user))));
        var outer = new byte[inner.Length + salt.Length];
        inner.CopyTo(outer, 0);
        salt.CopyTo(outer.AsSpan(inner.Length));
        return "md5" + Convert.ToHexStringLower(MD5.HashData(outer));
    }

    /// <summary>SASLInitialResponse: the mechanism, then the client's first message.</summary>
    public static byte[] SaslInitial(string mechanism, string clientFirst)
    {
        var body = new List<byte>();
        CString(body, mechanism);
        var data = Encoding.UTF8.GetBytes(clientFirst);
        Int32(body, data.Length);
        body.AddRange(data);
        return Message((byte)'p', body.ToArray());
    }

    /// <summary>SASLResponse: the client's final message.</summary>
    public static byte[] SaslResponse(string clientFinal) => Message((byte)'p', Encoding.UTF8.GetBytes(clientFinal));

    /// <summary>
    /// One statement in Postgres's extended protocol, in text both ways: Parse (no parameter types: Postgres infers them),
    /// Bind (each value as text, or NULL), Describe of the portal, Execute (every row), Sync.
    /// </summary>
    public static byte[] Extended(string query, IReadOnlyList<string?> parameters)
    {
        if (parameters.Count > short.MaxValue) throw new ArgumentOutOfRangeException(nameof(parameters), "A statement takes 32767 parameters at most.");
        var queryBytes = Encoding.UTF8.GetByteCount(query);
        var values = 0L;
        foreach (var value in parameters) values += 4 + (value is null ? 0 : Encoding.UTF8.GetByteCount(value));
        var parse = 1 + 4 + 1 + queryBytes + 1 + 2;
        var bind = 1 + 4 + 1 + 1 + 2 + 2 + values + 2;
        if (parse + bind > int.MaxValue - 64) throw new ArgumentOutOfRangeException(nameof(parameters), "A statement this large isn't one Postgres takes.");
        var all = new byte[parse + bind + 7 + 10 + 5];
        var span = all.AsSpan();
        var at = 0;
        void PutByte(byte b) => all[at++] = b;
        void PutInt32(int v)
        {
            BinaryPrimitives.WriteInt32BigEndian(all.AsSpan(at), v);
            at += 4;
        }
        void PutInt16(short v)
        {
            BinaryPrimitives.WriteInt16BigEndian(all.AsSpan(at), v);
            at += 2;
        }
        // Parse: the unnamed statement, the query, no parameter types (Postgres infers them).
        PutByte((byte)'P');
        PutInt32(parse - 1);
        PutByte(0);
        at += Encoding.UTF8.GetBytes(query, span[at..]);
        PutByte(0);
        PutInt16(0);
        // Bind: the unnamed portal and statement, every parameter text (no format codes), each value or NULL, every result text.
        PutByte((byte)'B');
        PutInt32((int)(bind - 1));
        PutByte(0);
        PutByte(0);
        PutInt16(0);
        PutInt16((short)parameters.Count);
        foreach (var value in parameters)
        {
            if (value is null)
            {
                PutInt32(-1);
                continue;
            }
            var length = Encoding.UTF8.GetBytes(value, span[(at + 4)..]);
            PutInt32(length);
            at += length;
        }
        PutInt16(0);
        // Describe the portal, execute it for every row, Sync.
        foreach (var tail in (ReadOnlySpan<byte>)[(byte)'D', 0, 0, 0, 6, (byte)'P', 0, (byte)'E', 0, 0, 0, 9, 0, 0, 0, 0, 0, (byte)'S', 0, 0, 0, 4])
            PutByte(tail);
        return all;
    }

    /// <summary>A simple Query: BEGIN, COMMIT.</summary>
    public static byte[] Query(string sql)
    {
        var body = new List<byte>();
        CString(body, sql);
        return Message((byte)'Q', body.ToArray());
    }

    /// <summary>Terminate: the polite goodbye.</summary>
    public static byte[] Terminate() => Message((byte)'X', []);

    // ---- Reading ----

    /// <summary>A startup packet's body (after its length): its protocol version or request code, and its parameters in order.</summary>
    public static (int Version, List<KeyValuePair<string, string>> Parameters) ParseStartup(byte[] body)
    {
        if (body.Length < 4) throw new PgProtocolException("a startup packet without its version");
        var version = BinaryPrimitives.ReadInt32BigEndian(body);
        var parameters = new List<KeyValuePair<string, string>>();
        var at = 4;
        while (at < body.Length && body[at] != 0)
        {
            var key = ReadCString(body, ref at);
            var value = ReadCString(body, ref at);
            parameters.Add(new(key, value));
        }
        return (version, parameters);
    }

    /// <summary>A PasswordMessage's password.</summary>
    public static string ParsePassword(byte[] body)
    {
        var at = 0;
        return ReadCString(body, ref at);
    }

    /// <summary>An ErrorResponse's (or NoticeResponse's) fields.</summary>
    public static PgError ParseError(byte[] body) => ParseError(body.AsSpan());

    /// <summary>An ErrorResponse's (or NoticeResponse's) fields.</summary>
    public static PgError ParseError(ReadOnlySpan<byte> body)
    {
        var fields = new Dictionary<char, string>();
        var at = 0;
        while (at < body.Length && body[at] != 0)
        {
            var code = (char)body[at++];
            fields[code] = ReadCString(body, ref at);
        }
        return new PgError(fields);
    }

    /// <summary>A RowDescription's columns.</summary>
    public static List<PgField> ParseRowDescription(byte[] body) => ParseRowDescription(body.AsSpan());

    /// <summary>A RowDescription's columns.</summary>
    public static List<PgField> ParseRowDescription(ReadOnlySpan<byte> body)
    {
        var count = BinaryPrimitives.ReadInt16BigEndian(body);
        var at = 2;
        var fields = new List<PgField>(count);
        for (var i = 0; i < count; i++)
        {
            var name = ReadCString(body, ref at);
            var table = BinaryPrimitives.ReadUInt32BigEndian(body[at..]);
            var column = BinaryPrimitives.ReadInt16BigEndian(body[(at + 4)..]);
            var type = BinaryPrimitives.ReadUInt32BigEndian(body[(at + 6)..]);
            var size = BinaryPrimitives.ReadInt16BigEndian(body[(at + 10)..]);
            var modifier = BinaryPrimitives.ReadInt32BigEndian(body[(at + 12)..]);
            var format = BinaryPrimitives.ReadInt16BigEndian(body[(at + 16)..]);
            at += 18;
            fields.Add(new PgField(name, table, column, type, size, modifier, format));
        }
        return fields;
    }

    /// <summary>A DataRow's values as text (the stand-in asks for text); null for SQL NULL.</summary>
    public static string?[] ParseDataRow(byte[] body)
    {
        var count = BinaryPrimitives.ReadInt16BigEndian(body);
        var values = new string?[count];
        var at = 2;
        for (var i = 0; i < count; i++)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(at));
            at += 4;
            if (length < 0) continue;
            values[i] = Encoding.UTF8.GetString(body, at, length);
            at += length;
        }
        return values;
    }

    /// <summary>A CommandComplete's tag: "SELECT 2", "INSERT 0 1", "CREATE TABLE".</summary>
    public static string ParseTag(byte[] body) => ParseTag(body.AsSpan());

    /// <summary>A CommandComplete's tag: "SELECT 2", "INSERT 0 1", "CREATE TABLE".</summary>
    public static string ParseTag(ReadOnlySpan<byte> body)
    {
        var at = 0;
        return ReadCString(body, ref at);
    }

    /// <summary>An Authentication message's code (0 ok, 3 cleartext, 5 md5, 10 SASL, 11 SASL continue, 12 SASL final).</summary>
    public static int AuthCode(byte[] body) => body.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(body) : -1;

    /// <summary>AuthenticationSASL's mechanisms.</summary>
    public static List<string> SaslMechanisms(byte[] body)
    {
        var list = new List<string>();
        var at = 4;
        while (at < body.Length && body[at] != 0) list.Add(ReadCString(body, ref at));
        return list;
    }

    private static string ReadCString(ReadOnlySpan<byte> body, ref int at)
    {
        var length = body[at..].IndexOf((byte)0);
        if (length < 0) throw new PgProtocolException("a string that never ends");
        var text = Encoding.UTF8.GetString(body.Slice(at, length));
        at += length + 1;
        return text;
    }

    private static void CString(List<byte> to, string text)
    {
        to.AddRange(Encoding.UTF8.GetBytes(text));
        to.Add(0);
    }

    private static void Int32(List<byte> to, int value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, value);
        to.AddRange(b.ToArray());
    }

    private static void Int16(List<byte> to, short value)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(b, value);
        to.AddRange(b.ToArray());
    }
}

/// <summary>
/// The client's half of SCRAM-SHA-256 (RFC 5802, 7677) as Postgres runs it: no channel binding ("n,,"), the user left out of
/// the first message (Postgres takes the startup's), the server's signature checked at the end. The password is used as
/// its UTF-8 bytes, as <see cref="Scram"/> makes Gitberth's verifiers: SASLprep leaves ASCII as it is.
/// </summary>
internal sealed class ScramClient(string password, string? nonce = null)
{
    public const string Mechanism = "SCRAM-SHA-256";

    /// <summary>The most iterations a server may ask for: a server that asks for more is refused, not waited on.</summary>
    public const int MaxIterations = 10_000_000;

    private readonly string _nonce = nonce ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
    private string? _firstBare;
    private byte[]? _serverSignature;

    /// <summary>client-first-message: "n,,n=,r=&lt;nonce&gt;".</summary>
    public string First()
    {
        _firstBare = "n=,r=" + _nonce;
        return "n,," + _firstBare;
    }

    /// <summary>client-final-message for the server's first: the proof that the client knows the password.</summary>
    public string Final(string serverFirst)
    {
        if (_firstBare is null) throw new InvalidOperationException("First comes first.");
        var parts = Attributes(serverFirst);
        if (!parts.TryGetValue('r', out var combined) || !combined.StartsWith(_nonce, StringComparison.Ordinal) || combined.Length == _nonce.Length)
            throw new PgProtocolException("the server's SCRAM nonce doesn't start with the client's");
        if (!parts.TryGetValue('s', out var saltText) || !parts.TryGetValue('i', out var iterationsText)
            || !int.TryParse(iterationsText, NumberStyles.None, CultureInfo.InvariantCulture, out var iterations) || iterations is < 1 or > MaxIterations)
            throw new PgProtocolException("the server's SCRAM salt or iteration count isn't one");
        byte[] salt;
        try
        {
            salt = Convert.FromBase64String(saltText);
        }
        catch (FormatException)
        {
            throw new PgProtocolException("the server's SCRAM salt isn't base64");
        }
        var salted = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);
        var clientKey = HMACSHA256.HashData(salted, "Client Key"u8);
        var storedKey = SHA256.HashData(clientKey);
        var withoutProof = "c=biws,r=" + combined;
        var authMessage = Encoding.UTF8.GetBytes(_firstBare + "," + serverFirst + "," + withoutProof);
        var signature = HMACSHA256.HashData(storedKey, authMessage);
        var proof = new byte[clientKey.Length];
        for (var i = 0; i < proof.Length; i++) proof[i] = (byte)(clientKey[i] ^ signature[i]);
        _serverSignature = HMACSHA256.HashData(HMACSHA256.HashData(salted, "Server Key"u8), authMessage);
        return withoutProof + ",p=" + Convert.ToBase64String(proof);
    }

    /// <summary>Whether the server's final message proves it knows the password too.</summary>
    public bool Verify(string serverFinal)
    {
        if (_serverSignature is null || !Attributes(serverFinal).TryGetValue('v', out var given)) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(given), _serverSignature);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static Dictionary<char, string> Attributes(string message) =>
        message.Split(',').Where(p => p.Length >= 2 && p[1] == '=').GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.First()[2..]);
}

/// <summary>How a sign-in to Postgres ended: <paramref name="Last"/> is its AuthenticationOk, or the ErrorResponse that refused it.</summary>
internal sealed record PgSignIn(bool Ok, PgMessage Last)
{
    public PgError? Error => Ok ? null : PgWire.ParseError(Last.Body);
}

/// <summary>Signs in to a Postgres server as a client: whichever way the server asks (SCRAM-SHA-256, md5 or cleartext).</summary>
internal static class PgSignInFlow
{
    /// <summary>
    /// Sends the startup packet and answers what the server asks until it says AuthenticationOk, or refuses: the messages
    /// after AuthenticationOk (ParameterStatus, BackendKeyData, ReadyForQuery) are left in the reader. A NegotiateProtocolVersion
    /// or a notice before then is passed over.
    /// </summary>
    public static async Task<PgSignIn> RunAsync(Stream stream, PgReader reader, int version, IReadOnlyList<KeyValuePair<string, string>> parameters,
        string password, CancellationToken ct)
    {
        var user = parameters.FirstOrDefault(p => p.Key == "user").Value ?? "";
        await stream.WriteAsync(PgWire.Startup(version, parameters), ct);
        ScramClient? scram = null;
        while (true)
        {
            var m = await reader.ReadAsync(ct) ?? throw new PgProtocolException("Postgres closed the connection while it signed in");
            switch ((char)m.Type)
            {
                case 'E':
                    return new PgSignIn(false, m);
                case 'N' or 'v':
                    continue;
                case 'R':
                    break;
                default:
                    throw new PgProtocolException($"Postgres sent '{(char)m.Type}' while it signed in");
            }
            switch (PgWire.AuthCode(m.Body))
            {
                case 0:
                    if (scram is not null) throw new PgProtocolException("Postgres said yes before SCRAM finished");
                    return new PgSignIn(true, m);
                case 3:
                    await stream.WriteAsync(PgWire.Password(password), ct);
                    break;
                case 5:
                    await stream.WriteAsync(PgWire.Password(PgWire.Md5Answer(user, password, m.Body.AsSpan(4, 4))), ct);
                    break;
                case 10:
                    if (!PgWire.SaslMechanisms(m.Body).Contains(ScramClient.Mechanism))
                        throw new PgProtocolException("Postgres asked for a SASL mechanism other than SCRAM-SHA-256");
                    scram = new ScramClient(password);
                    await stream.WriteAsync(PgWire.SaslInitial(ScramClient.Mechanism, scram.First()), ct);
                    break;
                case 11:
                    if (scram is null) throw new PgProtocolException("Postgres continued a SASL exchange that never began");
                    await stream.WriteAsync(PgWire.SaslResponse(scram.Final(Encoding.UTF8.GetString(m.Body, 4, m.Body.Length - 4))), ct);
                    break;
                case 12:
                    if (scram is null || !scram.Verify(Encoding.UTF8.GetString(m.Body, 4, m.Body.Length - 4)))
                        throw new PgProtocolException("Postgres's SCRAM signature doesn't prove it knows the password");
                    scram = null;
                    var ok = await reader.ReadAsync(ct) ?? throw new PgProtocolException("Postgres closed the connection after SCRAM");
                    if (ok.Type == (byte)'E') return new PgSignIn(false, ok);
                    if (ok.Type != (byte)'R' || PgWire.AuthCode(ok.Body) != 0) throw new PgProtocolException("Postgres didn't say yes after SCRAM");
                    return new PgSignIn(true, ok);
                default:
                    throw new PgProtocolException($"Postgres asked for a way to sign in the stand-in doesn't speak ({PgWire.AuthCode(m.Body).ToString(CultureInfo.InvariantCulture)})");
            }
        }
    }
}
