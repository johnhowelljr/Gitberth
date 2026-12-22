using System.Formats.Cbor;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The ways to sign in besides a password: two-step sign-in's codes (RFC 6238's own vectors, the time window, a code never
/// taken twice), its recovery codes (each once), requiring it of everyone, the lock-out counting wrong codes, an Owner's
/// reset and the command line's; passkeys through .NET's WebAuthn handler, with a software authenticator making real
/// registrations and signatures; and Google's and GitHub's flows against stand-ins: the state bound to the browser, PKCE,
/// Google's nonce and audience, and the linking rules (one account, one user; no user from a sign-in; no email match).
/// </summary>
public sealed class SignInWaysTests : IDisposable
{
    private const string First = "first-password-1234";

    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Db _db;
    private readonly SettingsService _settings;
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly AuditLog _audit = new();
    private readonly LoginThrottle _throttle = new();
    private DateTime _now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    public SignInWaysTests()
    {
        _connection.Open();
        _db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        using (var context = _db.CreateDbContext()) context.Database.EnsureCreated();
        _settings = new SettingsService(_db, _protector);
    }

    public void Dispose() => _connection.Dispose();

    private sealed record Rig(AdminAuthService Auth, UserAccounts Users, TwoStep TwoStep);

    private async Task<Rig> StartAsync()
    {
        var users = new UserAccounts(_db, _audit) { Now = () => _now };
        var twoStep = new TwoStep(_db, _protector, _settings, users, _audit) { Now = () => _now };
        var auth = new AdminAuthService(_settings, new GitberthOptions { DataDir = Path.GetTempPath(), InitialAdminPassword = First }, _throttle,
            NullLogger<AdminAuthService>.Instance, _audit, users, twoStep) { Now = () => _now };
        await auth.EnsureAdminPasswordAsync();
        return new Rig(auth, users, twoStep);
    }

    private static Who As(UserView user) => new(user.Id, user.UserName, user.Role);

    private static async Task<UserView> JoinAsync(UserAccounts users, string name, UserRole role, string password = "their-password-123")
    {
        var link = await users.InviteAsync(role, null, As(users.FirstOwner!));
        var (user, error) = await users.UseLinkAsync(link.Path![UserAccounts.LinkPath.Length..], name, null, null, password, "10.1.1.5");
        Assert.Null(error);
        return user!;
    }

    private static string CodeAt(string key, DateTime at) => Totp.Code(Totp.FromBase32(key), Totp.StepOf(at));

    // Two-step sign-in on for a user, with the key and the recovery codes it gave.
    private async Task<(string Key, IReadOnlyList<string> Codes)> TurnOnAsync(Rig rig, UserView user)
    {
        var setup = TwoStep.NewSetup(user.UserName);
        var (codes, error) = await rig.TwoStep.TurnOnAsync(user.Id, setup.Key, CodeAt(setup.Key, _now), "10.1.1.5");
        Assert.Null(error);
        return (setup.Key, codes!);
    }

    // ---- TOTP ----

    // RFC 6238's appendix B: eight digits, the three hash functions, each with its own seed.
    [Theory]
    [InlineData(59L, "94287082", "46119246", "90693936")]
    [InlineData(1111111109L, "07081804", "68084774", "25091201")]
    [InlineData(1111111111L, "14050471", "67062674", "99943326")]
    [InlineData(1234567890L, "89005924", "91819424", "93441116")]
    [InlineData(2000000000L, "69279037", "90698825", "38618901")]
    [InlineData(20000000000L, "65353130", "77737706", "47863826")]
    public void Codes_are_rfc_6238s_own(long seconds, string sha1, string sha256, string sha512)
    {
        var step = Totp.StepOf(DateTime.UnixEpoch.AddSeconds(seconds));
        Assert.Equal(sha1, Totp.Code(Encoding.ASCII.GetBytes("12345678901234567890"), step, 8));
        Assert.Equal(sha256, Totp.Code(Encoding.ASCII.GetBytes("12345678901234567890123456789012"), step, 8, "SHA256"));
        Assert.Equal(sha512, Totp.Code(Encoding.ASCII.GetBytes("1234567890123456789012345678901234567890123456789012345678901234"), step, 8, "SHA512"));
        // Six digits, as the apps show them, are the last six.
        Assert.Equal(sha1[2..], Totp.Code(Encoding.ASCII.GetBytes("12345678901234567890"), step));
    }

    [Fact]
    public void A_code_counts_one_step_either_side_of_now_and_never_again()
    {
        var key = Encoding.ASCII.GetBytes("12345678901234567890");
        var now = DateTime.UnixEpoch.AddSeconds(1111111111);
        var step = Totp.StepOf(now);
        Assert.Equal(step, Totp.Match(key, Totp.Code(key, step), now, 0));
        Assert.Equal(step - 1, Totp.Match(key, Totp.Code(key, step - 1), now, 0));
        Assert.Equal(step + 1, Totp.Match(key, Totp.Code(key, step + 1), now, 0));
        Assert.Null(Totp.Match(key, Totp.Code(key, step - 2), now, 0));
        Assert.Null(Totp.Match(key, Totp.Code(key, step + 2), now, 0));
        // Once a step signed in, its code and every earlier one are refused.
        Assert.Null(Totp.Match(key, Totp.Code(key, step), now, step));
        Assert.Null(Totp.Match(key, Totp.Code(key, step - 1), now, step));
        Assert.Equal(step + 1, Totp.Match(key, Totp.Code(key, step + 1), now, step));
        // Spaces are fine; anything but six digits isn't a code.
        var code = Totp.Code(key, step);
        Assert.Equal(step, Totp.Match(key, code[..3] + " " + code[3..], now, 0));
        Assert.Null(Totp.Match(key, "12345", now, 0));
        Assert.Null(Totp.Match(key, "abcdef", now, 0));
    }

    [Fact]
    public void Keys_are_base32_and_the_address_says_everything_an_app_needs()
    {
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Totp.Base32(Encoding.ASCII.GetBytes("12345678901234567890")));
        Assert.Equal("12345678901234567890", Encoding.ASCII.GetString(Totp.FromBase32("gezd gnbv gy3t qojq gezd gnbv gy3t qojq")!));
        Assert.Null(Totp.FromBase32("not base32!"));
        var key = Totp.NewKey();
        Assert.Equal(32, key.Length);
        Assert.Equal(20, Totp.FromBase32(key)!.Length);
        Assert.Equal($"otpauth://totp/Gitberth:dana?secret={key}&issuer=Gitberth&algorithm=SHA1&digits=6&period=30", Totp.Address("Gitberth", "dana", key));
        var svg = TwoStep.QrSvg(Totp.Address("Gitberth", "dana", key));
        Assert.StartsWith("<svg", svg);
        Assert.Contains("<path d=\"M", svg);
    }

    // ---- Two-step sign-in ----

    [Fact]
    public async Task Turned_on_the_password_alone_no_longer_signs_in_and_a_code_is_taken_once()
    {
        var rig = await StartAsync();
        var dana = await JoinAsync(rig.Users, "dana", UserRole.Developer);
        Assert.Equal(NextStep.None, (await rig.Auth.PasswordStepAsync("dana", "their-password-123", "10.1.1.6")).Next);

        // A wrong first code turns nothing on.
        var setup = TwoStep.NewSetup("dana");
        var (none, wrong) = await rig.TwoStep.TurnOnAsync(dana.Id, setup.Key, "000000" == CodeAt(setup.Key, _now) ? "111111" : "000000", null);
        Assert.Null(none);
        Assert.Contains("isn't right", wrong);
        Assert.Null(rig.Users.Find(dana.Id)!.TwoStepSince);

        var (codes, error) = await rig.TwoStep.TurnOnAsync(dana.Id, setup.Key, CodeAt(setup.Key, _now), "10.1.1.6");
        Assert.Null(error);
        Assert.Equal(10, codes!.Count);
        Assert.All(codes, c => Assert.Matches("^[a-z2-9]{5}-[a-z2-9]{5}$", c));
        Assert.Equal(10, codes.Distinct().Count());
        Assert.NotNull(rig.Users.Find(dana.Id)!.TwoStepSince);
        Assert.Contains(_audit.Entries, e => e.Action == "auth.twostep.on" && e.Target == "dana");
        // The key is kept encrypted.
        await using (var db = _db.CreateDbContext())
            Assert.DoesNotContain(setup.Key, (await db.Users.SingleAsync(u => u.Id == dana.Id)).TwoStepSecret);

        var (user, problem, next) = await rig.Auth.PasswordStepAsync("dana", "their-password-123", "10.1.1.6");
        Assert.Equal(NextStep.Code, next);
        Assert.Equal(dana.Id, user!.Id);
        Assert.Null(problem);
        // The one-step check never signs a two-step user in.
        Assert.Null((await rig.Auth.CheckAsync("dana", "their-password-123", "10.1.1.6")).User);

        // The code that turned it on was its step's: the next step's code works, once.
        _now = _now.AddSeconds(30);
        var code = CodeAt(setup.Key, _now);
        Assert.True((await rig.TwoStep.CheckAsync(dana.Id, code, "10.1.1.6")).Ok);
        var again = await rig.TwoStep.CheckAsync(dana.Id, code, "10.1.1.6");
        Assert.False(again.Ok);
        Assert.Contains("used already", again.Error);
    }

    [Fact]
    public async Task Each_recovery_code_signs_in_once_and_new_ones_replace_them()
    {
        var rig = await StartAsync();
        var dana = await JoinAsync(rig.Users, "dana", UserRole.Developer);
        var (key, codes) = await TurnOnAsync(rig, dana);

        var used = await rig.TwoStep.CheckAsync(dana.Id, codes[3].ToUpperInvariant().Replace("-", " "), "10.1.1.6");
        Assert.True(used.Ok);
        Assert.True(used.Recovery);
        Assert.Equal(9, used.RecoveryLeft);
        Assert.False((await rig.TwoStep.CheckAsync(dana.Id, codes[3], "10.1.1.6")).Ok);
        Assert.Equal(9, await rig.TwoStep.RecoveryLeftAsync(dana.Id));
        Assert.Contains(_audit.Entries, e => e.Action == "auth.recovery.used" && e.Summary.Contains("9 left", StringComparison.Ordinal));
        // Only hashes are kept.
        await using (var db = _db.CreateDbContext())
            Assert.DoesNotContain(await db.UserRecoveryCodes.Select(c => c.CodeHash).ToListAsync(), h => codes.Any(c => h.Contains(c.Replace("-", ""), StringComparison.Ordinal)));

        _now = _now.AddSeconds(30);
        var (fresh, error) = await rig.TwoStep.NewCodesAsync(dana.Id, CodeAt(key, _now), null);
        Assert.Null(error);
        Assert.Equal(10, await rig.TwoStep.RecoveryLeftAsync(dana.Id));
        Assert.False((await rig.TwoStep.CheckAsync(dana.Id, codes[5], "10.1.1.6")).Ok);
        Assert.True((await rig.TwoStep.CheckAsync(dana.Id, fresh![0], "10.1.1.6")).Ok);

        // Off with a code: the password alone signs in again, and the codes are gone.
        _now = _now.AddSeconds(30);
        Assert.Null(await rig.TwoStep.TurnOffAsync(dana.Id, CodeAt(key, _now), null));
        Assert.Null(rig.Users.Find(dana.Id)!.TwoStepSince);
        Assert.Equal(0, await rig.TwoStep.RecoveryLeftAsync(dana.Id));
        Assert.Equal(NextStep.None, (await rig.Auth.PasswordStepAsync("dana", "their-password-123", "10.1.1.6")).Next);
    }

    [Fact]
    public async Task Required_of_everyone_those_without_it_set_it_up_and_a_passkey_counts_as_both_steps()
    {
        var rig = await StartAsync();
        var owner = rig.Users.FirstOwner!;
        var admin = await JoinAsync(rig.Users, "ada", UserRole.Admin);
        var dana = await JoinAsync(rig.Users, "dana", UserRole.Developer);

        Assert.NotNull(await rig.TwoStep.SetRequiredAsync(true, As(admin)));
        Assert.False(await rig.TwoStep.RequiredAsync());
        Assert.Null(await rig.TwoStep.SetRequiredAsync(true, As(owner)));
        Assert.True(await rig.TwoStep.RequiredAsync());
        Assert.Contains(_audit.Entries, e => e.Action == "auth.twostep.required");

        Assert.Equal(NextStep.Setup, (await rig.Auth.PasswordStepAsync("dana", "their-password-123", "10.1.1.6")).Next);
        Assert.Equal(NextStep.Setup, await rig.Auth.NextAsync(rig.Users.Find(dana.Id)!, SignInWay.GitHub));
        Assert.Equal(NextStep.Setup, await rig.Auth.NextAsync(rig.Users.Find(dana.Id)!, SignInWay.Link));
        Assert.Equal(NextStep.None, await rig.Auth.NextAsync(rig.Users.Find(dana.Id)!, SignInWay.Passkey));
        await TurnOnAsync(rig, dana);
        Assert.Equal(NextStep.Code, (await rig.Auth.PasswordStepAsync("dana", "their-password-123", "10.1.1.6")).Next);
    }

    [Fact]
    public async Task Wrong_codes_count_toward_the_lock_out_as_wrong_passwords_do()
    {
        var rig = await StartAsync();
        var dana = await JoinAsync(rig.Users, "dana", UserRole.Developer);
        await TurnOnAsync(rig, dana);
        var steps = new SignInSteps { Now = () => _now };
        var token = steps.Start(rig.Users.Find(dana.Id)!, SignInWay.Password, "/", NextStep.Code);
        var pending = steps.Find(token)!;
        for (var i = 0; i < LoginThrottle.MaxFailures - 1; i++) Assert.False(rig.Auth.CodeFailed(pending, "10.1.1.6", "a wrong code"));
        Assert.True(rig.Auth.CodeFailed(pending, "10.1.1.6", "a wrong code"));
        Assert.True(rig.Auth.IsLocked("10.1.1.6", "dana"));
        // Locked out, even the right password is refused from there.
        var (user, error, _) = await rig.Auth.PasswordStepAsync("dana", "their-password-123", "10.1.1.6");
        Assert.Null(user);
        Assert.Contains("Too many", error);
        Assert.Contains(_audit.Entries, e => e.Action == "auth.signin.failed" && e.Summary.Contains("second step", StringComparison.Ordinal));
        // A pending sign-in lasts ten minutes, and ends when it's done.
        _now = _now.AddMinutes(11);
        Assert.Null(steps.Find(token));
    }

    [Fact]
    public async Task An_owner_or_admin_resets_someones_second_step_but_an_admin_no_owners()
    {
        var rig = await StartAsync();
        var owner = rig.Users.FirstOwner!;
        var admin = await JoinAsync(rig.Users, "ada", UserRole.Admin);
        var dana = await JoinAsync(rig.Users, "dana", UserRole.Developer);
        var viewer = await JoinAsync(rig.Users, "vic", UserRole.Viewer);
        await TurnOnAsync(rig, dana);
        await TurnOnAsync(rig, rig.Users.Find(owner.Id)!);

        Assert.NotNull(await rig.TwoStep.ResetAsync(dana.Id, As(viewer)));
        Assert.NotNull(await rig.TwoStep.ResetAsync(owner.Id, As(admin)));
        Assert.NotNull(await rig.TwoStep.ResetAsync(owner.Id, As(owner)));
        Assert.Null(await rig.TwoStep.ResetAsync(dana.Id, As(admin)));
        Assert.Null(rig.Users.Find(dana.Id)!.TwoStepSince);
        Assert.Equal(0, await rig.TwoStep.RecoveryLeftAsync(dana.Id));
        Assert.Contains(_audit.Entries, e => e.Action == "auth.twostep.reset" && e.Target == "dana");
        Assert.Equal(NextStep.None, (await rig.Auth.PasswordStepAsync("dana", "their-password-123", "10.1.1.6")).Next);
    }

    [Theory]
    [InlineData(new[] { "--reset-password" }, true, null, false)]
    [InlineData(new[] { "--reset-admin-password" }, true, null, false)]
    [InlineData(new[] { "--reset-password", "dana" }, true, "dana", false)]
    [InlineData(new[] { "--reset-password", "dana", "--two-step-off" }, true, "dana", true)]
    [InlineData(new[] { "--reset-password", "--two-step-off" }, true, null, true)]
    [InlineData(new[] { "--neon-standin" }, false, null, false)]
    public void The_command_lines_reset_takes_two_step_off_when_asked(string[] args, bool reset, string? user, bool off) =>
        Assert.Equal((reset, user, off), AdminAuthService.ResetArguments(args));

    [Fact]
    public async Task The_command_line_turns_a_users_second_step_off_with_their_new_password()
    {
        var dir = Directory.CreateTempSubdirectory("gb-twostep-").FullName;
        try
        {
            var options = new GitberthOptions { DataDir = dir };
            var file = new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={options.DbPath}").Options;
            await using (var db = new GitberthDb(file))
            {
                await db.Database.EnsureCreatedAsync();
                db.Users.Add(new GitberthUser { UserName = "admin", NormalizedName = "admin", DisplayName = "admin", Role = UserRole.Owner, PasswordHash = AdminPassword.Hash(First) });
                db.Users.Add(new GitberthUser { UserName = "dana", NormalizedName = "dana", DisplayName = "dana", Role = UserRole.Developer, PasswordHash = AdminPassword.Hash(First),
                    TwoStepSecret = "x", TwoStepSince = _now, TwoStepLastStep = 5 });
                await db.SaveChangesAsync();
                db.UserRecoveryCodes.Add(new UserRecoveryCode { UserId = 2, CodeHash = "h" });
                await db.SaveChangesAsync();
            }
            var output = new StringWriter();
            Assert.Equal(0, await AdminAuthService.ResetAsync(options, output, new StringWriter(), "dana"));
            Assert.Contains("still signs in in two steps", output.ToString());
            output = new StringWriter();
            Assert.Equal(0, await AdminAuthService.ResetAsync(options, output, new StringWriter(), "dana", twoStepOff: true));
            Assert.Contains("two-step sign-in is off", output.ToString());
            await using (var db = new GitberthDb(file))
            {
                var dana = await db.Users.SingleAsync(u => u.UserName == "dana");
                Assert.Null(dana.TwoStepSince);
                Assert.Null(dana.TwoStepSecret);
                Assert.Equal(0, await db.UserRecoveryCodes.CountAsync());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Passkeys ----

    private const string Host = "gitberth.example.com";
    private const string Origin = "https://" + Host;

    private static HttpContext Context(string origin = Origin)
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString(Host);
        context.Request.Headers.Origin = origin;
        context.Connection.RemoteIpAddress = IPAddress.Parse("10.1.1.6");
        return context;
    }

    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromB64(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    /// <summary>A passkey on a software authenticator: a P-256 key, its credential ID and its counter.</summary>
    private sealed class Authenticator
    {
        public ECDsa Key { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public byte[] CredentialId { get; } = RandomNumberGenerator.GetBytes(16);
        public uint Counter { get; set; }
        public byte[]? UserHandle { get; set; }

        private static byte[] AuthData(string rpId, byte flags, uint counter, byte[]? attested)
        {
            var data = new List<byte>(SHA256.HashData(Encoding.UTF8.GetBytes(rpId))) { flags };
            data.AddRange([(byte)(counter >> 24), (byte)(counter >> 16), (byte)(counter >> 8), (byte)counter]);
            if (attested is not null) data.AddRange(attested);
            return data.ToArray();
        }

        // navigator.credentials.create(), as the browser's toJSON() writes its answer: "none" attestation.
        public string Create(JsonNode options, string origin, string? rpIdOverride = null)
        {
            var rpId = rpIdOverride ?? options["rp"]?["id"]?.GetValue<string>() ?? Host;
            UserHandle = FromB64(options["user"]!["id"]!.GetValue<string>());
            var clientData = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["type"] = "webauthn.create", ["challenge"] = options["challenge"]!.GetValue<string>(), ["origin"] = origin, ["crossOrigin"] = false,
            }.ToJsonString());
            var p = Key.ExportParameters(false);
            var cose = new CborWriter();
            cose.WriteStartMap(5);
            cose.WriteInt32(1); cose.WriteInt32(2);
            cose.WriteInt32(3); cose.WriteInt32(-7);
            cose.WriteInt32(-1); cose.WriteInt32(1);
            cose.WriteInt32(-2); cose.WriteByteString(p.Q.X!);
            cose.WriteInt32(-3); cose.WriteByteString(p.Q.Y!);
            cose.WriteEndMap();
            var attested = new List<byte>(new byte[16]) { (byte)(CredentialId.Length >> 8), (byte)CredentialId.Length };
            attested.AddRange(CredentialId);
            attested.AddRange(cose.Encode());
            var authData = AuthData(rpId, 0x45, Counter, attested.ToArray());
            var attestation = new CborWriter();
            attestation.WriteStartMap(3);
            attestation.WriteTextString("fmt"); attestation.WriteTextString("none");
            attestation.WriteTextString("attStmt"); attestation.WriteStartMap(0); attestation.WriteEndMap();
            attestation.WriteTextString("authData"); attestation.WriteByteString(authData);
            attestation.WriteEndMap();
            return new JsonObject
            {
                ["id"] = B64(CredentialId), ["rawId"] = B64(CredentialId), ["type"] = "public-key", ["authenticatorAttachment"] = "platform",
                ["clientExtensionResults"] = new JsonObject(),
                ["response"] = new JsonObject
                {
                    ["clientDataJSON"] = B64(clientData), ["attestationObject"] = B64(attestation.Encode()), ["transports"] = new JsonArray("internal"),
                },
            }.ToJsonString();
        }

        // navigator.credentials.get(): the counter goes up, and the device signs its data and the client data's hash.
        public string Get(JsonNode options, string origin, Func<byte[], byte[]>? tamper = null)
        {
            var rpId = options["rpId"]?.GetValue<string>() ?? Host;
            var clientData = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["type"] = "webauthn.get", ["challenge"] = options["challenge"]!.GetValue<string>(), ["origin"] = origin, ["crossOrigin"] = false,
            }.ToJsonString());
            Counter++;
            var authData = AuthData(rpId, 0x05, Counter, null);
            var signature = Key.SignData([.. authData, .. SHA256.HashData(clientData)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            if (tamper is not null) signature = tamper(signature);
            return new JsonObject
            {
                ["id"] = B64(CredentialId), ["rawId"] = B64(CredentialId), ["type"] = "public-key", ["authenticatorAttachment"] = "platform",
                ["clientExtensionResults"] = new JsonObject(),
                ["response"] = new JsonObject
                {
                    ["clientDataJSON"] = B64(clientData), ["authenticatorData"] = B64(authData), ["signature"] = B64(signature), ["userHandle"] = B64(UserHandle!),
                },
            }.ToJsonString();
        }
    }

    [Fact]
    public async Task A_passkey_is_added_and_signs_its_user_in_once_per_ceremony_from_gitberths_own_origin()
    {
        var rig = await StartAsync();
        var dana = await JoinAsync(rig.Users, "dana", UserRole.Developer);
        var passkeys = new Passkeys(_db, rig.Users, new ServiceCollection().BuildServiceProvider(), _audit) { Now = () => _now };
        var device = new Authenticator();

        var (ceremony, optionsJson) = await passkeys.CreationOptionsAsync(dana, Context());
        var options = JsonNode.Parse(optionsJson)!;
        Assert.Equal("dana", options["user"]!["name"]!.GetValue<string>());
        Assert.Equal("required", options["authenticatorSelection"]?["residentKey"]?.GetValue<string>());
        var (added, error) = await passkeys.AddAsync(dana, ceremony, device.Create(options, Origin), "Laptop", Context());
        Assert.Null(error);
        Assert.Equal("Laptop", added!.Name);
        Assert.Contains(_audit.Entries, e => e.Action == "auth.passkey.added" && e.Target == "dana");
        // The same ceremony takes no second credential.
        Assert.Null((await passkeys.AddAsync(dana, ceremony, new Authenticator().Create(options, Origin), "Again", Context())).Passkey);

        var (signIn, requestJson) = await passkeys.RequestOptionsAsync(Context());
        var request = JsonNode.Parse(requestJson)!;
        var answer = device.Get(request, Origin);
        var (user, problem) = await passkeys.VerifyAsync(signIn, answer, Context());
        Assert.Null(problem);
        Assert.Equal(dana.Id, user!.Id);
        Assert.NotNull((await passkeys.ListAsync(dana.Id)).Single().LastUsedAt);
        // A signature counts for its own ceremony alone.
        Assert.Null((await passkeys.VerifyAsync(signIn, answer, Context())).User);
        // A passkey user signs in without a second step, even with two-step sign-in on.
        await TurnOnAsync(rig, rig.Users.Find(dana.Id)!);
        Assert.Equal(NextStep.None, await rig.Auth.NextAsync(rig.Users.Find(dana.Id)!, SignInWay.Passkey));
    }

    [Fact]
    public async Task A_passkeys_signature_from_another_origin_or_tampered_signs_no_one_in()
    {
        var rig = await StartAsync();
        var dana = await JoinAsync(rig.Users, "dana", UserRole.Developer);
        var passkeys = new Passkeys(_db, rig.Users, new ServiceCollection().BuildServiceProvider(), _audit) { Now = () => _now };
        var device = new Authenticator();
        var (ceremony, optionsJson) = await passkeys.CreationOptionsAsync(dana, Context());
        Assert.Null((await passkeys.AddAsync(dana, ceremony, device.Create(JsonNode.Parse(optionsJson)!, Origin), "Phone", Context())).Error);

        // Made on another site's page.
        var (c1, r1) = await passkeys.RequestOptionsAsync(Context());
        Assert.Null((await passkeys.VerifyAsync(c1, device.Get(JsonNode.Parse(r1)!, "https://evil.example.net"), Context())).User);
        // A signature that isn't the device's.
        var (c2, r2) = await passkeys.RequestOptionsAsync(Context());
        Assert.Null((await passkeys.VerifyAsync(c2, device.Get(JsonNode.Parse(r2)!, Origin, s => { s[^1] ^= 1; return s; }), Context())).User);
        // Another device's key under this passkey's ID.
        var (c3, r3) = await passkeys.RequestOptionsAsync(Context());
        var impostor = new Authenticator { UserHandle = device.UserHandle };
        var forged = impostor.Get(JsonNode.Parse(r3)!, Origin).Replace(B64(impostor.CredentialId), B64(device.CredentialId));
        Assert.Null((await passkeys.VerifyAsync(c3, forged, Context())).User);
        // Its own options, too late.
        var (c4, r4) = await passkeys.RequestOptionsAsync(Context());
        _now = _now.AddMinutes(6);
        Assert.Null((await passkeys.VerifyAsync(c4, device.Get(JsonNode.Parse(r4)!, Origin), Context())).User);
        // A credential made for another site's host isn't added.
        var (c5, o5) = await passkeys.CreationOptionsAsync(dana, Context());
        Assert.Null((await passkeys.AddAsync(dana, c5, new Authenticator().Create(JsonNode.Parse(o5)!, Origin, rpIdOverride: "evil.example.net"), "Other", Context())).Passkey);
        Assert.Single(await passkeys.ListAsync(dana.Id));
        // Only its own user removes it.
        var owner = rig.Users.FirstOwner!;
        var id = (await passkeys.ListAsync(dana.Id)).Single().Id;
        Assert.NotNull(await passkeys.RemoveAsync(dana.Id, id, As(owner)));
        Assert.Null(await passkeys.RemoveAsync(dana.Id, id, As(dana)));
        Assert.Empty(await passkeys.ListAsync(dana.Id));
        Assert.Contains(_audit.Entries, e => e.Action == "auth.passkey.removed");
    }

    // ---- Google and GitHub ----

    /// <summary>GitHub's and Google's OAuth endpoints as stand-ins: codes they gave, the PKCE challenge each was for, and who.</summary>
    private sealed class Providers : HttpMessageHandler, IHttpClientFactory
    {
        public readonly Dictionary<string, (string Challenge, string Who, string? Nonce, string ClientId)> Codes = new();
        public string GoogleAudience { get; set; } = "google-client";
        public List<string> Calls { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        // What the provider's page does when the user agrees: a code for this flow, back to the callback.
        public string Approve(string authorizeUrl, string who)
        {
            var q = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(authorizeUrl).Query);
            Assert.Equal("S256", q["code_challenge_method"].ToString());
            var code = "code-" + Guid.NewGuid().ToString("N");
            Codes[code] = (q["code_challenge"].ToString(), who, q.TryGetValue("nonce", out var n) ? n.ToString() : null, q["client_id"].ToString());
            return code;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add(request.RequestUri!.AbsoluteUri);
            if (request.Method == HttpMethod.Post)
            {
                var form = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
                if (!Codes.Remove(form["code"].ToString(), out var issued)
                    || B64(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))) != issued.Challenge
                    || form["client_secret"] != "the-secret")
                    return Json(HttpStatusCode.BadRequest, new JsonObject { ["error"] = "invalid_grant" });
                if (request.RequestUri.Host == "github.com") return Json(HttpStatusCode.OK, new JsonObject { ["access_token"] = "gho_" + issued.Who, ["token_type"] = "bearer" });
                var claims = new JsonObject
                {
                    ["iss"] = "https://accounts.google.com", ["aud"] = GoogleAudience, ["sub"] = "sub-" + issued.Who, ["email"] = issued.Who + "@example.com",
                    ["nonce"] = issued.Nonce, ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
                };
                return Json(HttpStatusCode.OK, new JsonObject { ["id_token"] = "e30." + B64(Encoding.UTF8.GetBytes(claims.ToJsonString())) + ".c2ln", ["access_token"] = "ya29" });
            }
            var who = request.Headers.Authorization?.Parameter?["gho_".Length..];
            return who is null ? Json(HttpStatusCode.Unauthorized, new JsonObject { ["message"] = "Bad credentials" })
                : Json(HttpStatusCode.OK, new JsonObject { ["id"] = 1000 + who.Length, ["login"] = who, ["email"] = "dana@example.com" });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, JsonObject body) =>
            new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }

    private async Task<(OAuthSignIn OAuth, Providers Providers)> ProvidersAsync(Rig rig)
    {
        var providers = new Providers();
        var oauth = new OAuthSignIn(_settings, providers, _db, rig.Users, _audit) { Now = () => _now };
        var owner = As(rig.Users.FirstOwner!);
        Assert.Null(await oauth.SaveAsync("github", "github-client", "the-secret", owner));
        Assert.Null(await oauth.SaveAsync("google", "google-client", "the-secret", owner));
        return (oauth, providers);
    }

    // A whole flow: started (for a sign-in, or a link for a user), approved at the provider as someone, and back at the callback.
    // A link is started and finished by one sign-in of the user's (its key).
    private static async Task<OAuthOutcome> FlowAsync(OAuthSignIn oauth, Providers providers, string provider, string who, int? linkFor = null,
        string root = "https://gitberth.example.com", Func<string, string>? cookie = null)
    {
        var caller = linkFor is { } id ? AdminAuthService.Keyed(AdminAuthService.Principal(id, "linking", "")).User : null;
        var (url, state, code) = await oauth.StartAsync(provider, root + OAuthSignIn.CallbackPath(provider), linkFor, "/apps", caller?.FindFirst(AdminAuthService.KeyClaim)!.Value);
        Assert.Null(code);
        var given = providers.Approve(url!, who);
        return await oauth.FinishAsync(provider, given, state, cookie is null ? state : cookie(state!), null, "10.1.1.6", caller);
    }

    [Fact]
    public async Task Providers_are_an_owners_to_set_and_their_secrets_are_kept_encrypted()
    {
        var rig = await StartAsync();
        var admin = await JoinAsync(rig.Users, "ada", UserRole.Admin);
        var oauth = new OAuthSignIn(_settings, new Providers(), _db, rig.Users, _audit);
        Assert.Equal("off", (await oauth.StartAsync("github", "https://gitberth.example.com/signin/github/callback", null, "/")).Code);
        Assert.NotNull(await oauth.SaveAsync("github", "github-client", "the-secret", As(admin)));
        Assert.Null(await oauth.SaveAsync("github", "github-client", "the-secret", As(rig.Users.FirstOwner!)));
        Assert.NotEqual("the-secret", await _settings.GetAsync(SettingKeys.GitHubSignInClientSecret));
        Assert.True((await oauth.GetAsync("github")).On);
        var entry = _audit.Entries.First(e => e.Action == "auth.provider.changed");
        Assert.DoesNotContain("the-secret", JsonSerializer.Serialize(entry));
        // An ID alone keeps the saved secret.
        Assert.Null(await oauth.SaveAsync("github", "github-client-2", "", As(rig.Users.FirstOwner!)));
        Assert.Equal("the-secret", await _settings.GetSecretAsync(SettingKeys.GitHubSignInClientSecret));
        // Google takes https and localhost only; GitHub any address.
        Assert.False(OAuthSignIn.Takes("google", new Uri("http://10.1.1.80:8080/")));
        Assert.True(OAuthSignIn.Takes("google", new Uri("http://localhost:8080/")));
        Assert.True(OAuthSignIn.Takes("google", new Uri("https://gitberth.example.com/")));
        Assert.True(OAuthSignIn.Takes("github", new Uri("http://10.1.1.80:8080/")));
        Assert.Equal("http://10.1.1.80:8080/signin/github/callback", OAuthSignIn.CallbackAddress("http://10.1.1.80:8080/", "github"));
    }

    [Fact]
    public async Task A_github_account_signs_in_only_the_user_who_linked_it_never_by_email_and_never_a_new_user()
    {
        var rig = await StartAsync();
        var dana = await JoinAsync(rig.Users, "dana", UserRole.Developer);
        await rig.Users.UpdateProfileAsync(dana.Id, null, "dana@example.com");
        var erin = await JoinAsync(rig.Users, "erin", UserRole.Viewer);
        var (oauth, providers) = await ProvidersAsync(rig);
        var count = rig.Users.All.Count;

        // Not linked yet: the email the account has is dana's, and still nobody is signed in, and nobody is made.
        var refused = await FlowAsync(oauth, providers, "github", "dana-gh");
        Assert.Null(refused.User);
        Assert.Equal("unlinked", refused.Code);
        Assert.Equal(count, rig.Users.All.Count);
        Assert.Contains(_audit.Entries, e => e.Action == "auth.signin.failed" && e.Summary.Contains("isn't linked", StringComparison.Ordinal));

        var linked = await FlowAsync(oauth, providers, "github", "dana-gh", linkFor: dana.Id);
        Assert.Null(linked.Code);
        Assert.True(linked.Link);
        Assert.Contains(_audit.Entries, e => e.Action == "auth.account.linked" && e.Target == "dana");
        Assert.Equal("dana-gh", (await oauth.LinkedAsync(dana.Id)).Single().Name);

        var signedIn = await FlowAsync(oauth, providers, "github", "dana-gh");
        Assert.Equal(dana.Id, signedIn.User!.Id);
        Assert.Equal(SignInWay.GitHub, signedIn.Way);
        Assert.Equal("/apps", signedIn.Next);
        // One account is one user's.
        Assert.Equal("taken", (await FlowAsync(oauth, providers, "github", "dana-gh", linkFor: erin.Id)).Code);
        // Unlinked, it signs no one in.
        var row = (await oauth.LinkedAsync(dana.Id)).Single();
        Assert.NotNull(await oauth.UnlinkAsync(dana.Id, row.Id, As(erin)));
        Assert.Null(await oauth.UnlinkAsync(dana.Id, row.Id, As(dana)));
        Assert.Equal("unlinked", (await FlowAsync(oauth, providers, "github", "dana-gh")).Code);
    }

    [Fact]
    public async Task The_state_must_be_this_browsers_and_counts_once_and_pkce_is_checked()
    {
        var rig = await StartAsync();
        var dana = await JoinAsync(rig.Users, "dana", UserRole.Developer);
        var (oauth, providers) = await ProvidersAsync(rig);
        Assert.Null((await FlowAsync(oauth, providers, "github", "dana-gh", linkFor: dana.Id)).Code);

        // Another browser's cookie (a sign-in started by someone else, ended in this browser) is refused.
        Assert.Equal("state", (await FlowAsync(oauth, providers, "github", "dana-gh", cookie: _ => "someone-elses-state")).Code);
        Assert.Equal("state", (await FlowAsync(oauth, providers, "github", "dana-gh", cookie: _ => "")).Code);

        // A callback replayed: its state was used.
        var (url, state, _) = await oauth.StartAsync("github", "https://gitberth.example.com/signin/github/callback", null, "/");
        var code = providers.Approve(url!, "dana-gh");
        Assert.Equal(dana.Id, (await oauth.FinishAsync("github", code, state, state, null, "10.1.1.6")).User!.Id);
        Assert.Equal("state", (await oauth.FinishAsync("github", code, state, state, null, "10.1.1.6")).Code);

        // A code given for another flow's challenge fails the exchange (PKCE), and a cancel at the provider says so.
        var (url2, state2, _) = await oauth.StartAsync("github", "https://gitberth.example.com/signin/github/callback", null, "/");
        var (url3, _, _) = await oauth.StartAsync("github", "https://gitberth.example.com/signin/github/callback", null, "/");
        Assert.Equal("failed", (await oauth.FinishAsync("github", providers.Approve(url3!, "dana-gh"), state2, state2, null, "10.1.1.6")).Code);
        var (_, state4, _) = await oauth.StartAsync("github", "https://gitberth.example.com/signin/github/callback", null, "/");
        Assert.Equal("cancelled", (await oauth.FinishAsync("github", null, state4, state4, "access_denied", "10.1.1.6")).Code);
        // Too late.
        var (url5, state5, _) = await oauth.StartAsync("github", "https://gitberth.example.com/signin/github/callback", null, "/");
        _now = _now.AddMinutes(11);
        Assert.Equal("state", (await oauth.FinishAsync("github", providers.Approve(url5!, "dana-gh"), state5, state5, null, "10.1.1.6")).Code);
        Assert.Contains("code_challenge=", url2);
    }

    [Fact]
    public async Task Google_needs_https_and_its_id_token_for_this_client_and_flow()
    {
        var rig = await StartAsync();
        var dana = await JoinAsync(rig.Users, "dana", UserRole.Developer);
        var (oauth, providers) = await ProvidersAsync(rig);
        Assert.Equal("https", (await oauth.StartAsync("google", "http://10.1.1.80:8080/signin/google/callback", null, "/")).Code);
        var (url, _, _) = await oauth.StartAsync("google", "https://gitberth.example.com/signin/google/callback", null, "/");
        Assert.Contains("scope=openid%20email", url);
        Assert.Contains("nonce=", url);

        Assert.Null((await FlowAsync(oauth, providers, "google", "dana", linkFor: dana.Id)).Code);
        Assert.Equal("dana@example.com", (await oauth.LinkedAsync(dana.Id)).Single().Name);
        Assert.Equal(dana.Id, (await FlowAsync(oauth, providers, "google", "dana")).User!.Id);
        Assert.Equal(dana.Id, (await FlowAsync(oauth, providers, "google", "dana", root: "http://localhost:8080")).User!.Id);
        // A token for another client is refused.
        providers.GoogleAudience = "another-client";
        Assert.Equal("failed", (await FlowAsync(oauth, providers, "google", "dana")).Code);
        // A token without this flow's nonce, or expired, names no one.
        var now = DateTime.UtcNow;
        string Token(JsonObject c) => "e30." + B64(Encoding.UTF8.GetBytes(c.ToJsonString())) + ".c2ln";
        JsonObject Claims(string nonce, long exp, string iss = "https://accounts.google.com") =>
            new() { ["iss"] = iss, ["aud"] = "google-client", ["sub"] = "s1", ["nonce"] = nonce, ["exp"] = exp };
        var later = new DateTimeOffset(now.AddHours(1)).ToUnixTimeSeconds();
        Assert.NotNull(OAuthSignIn.GoogleIdentity(Token(Claims("n1", later)), "google-client", "n1", now));
        Assert.Null(OAuthSignIn.GoogleIdentity(Token(Claims("n2", later)), "google-client", "n1", now));
        Assert.Null(OAuthSignIn.GoogleIdentity(Token(Claims("n1", new DateTimeOffset(now.AddMinutes(-1)).ToUnixTimeSeconds())), "google-client", "n1", now));
        Assert.Null(OAuthSignIn.GoogleIdentity(Token(Claims("n1", later, iss: "https://evil.example.net")), "google-client", "n1", now));
    }

    // ---- The security review of 2026-12-21 ----

    // A sign-in's cookie for a user, keyed and tied as the sign-in page makes it: the browser's.
    private static System.Security.Claims.ClaimsPrincipal SignedIn(UserView user) =>
        AdminAuthService.Keyed(AdminAuthService.Principal(user)).User;

    // A copied cookie (an app on another port of Gitberth's host gets it) started a link to the attacker's GitHub account.
    [Fact]
    public async Task A_link_isnt_started_by_a_cookie_alone()
    {
        var rig = await StartAsync();
        var dana = await JoinAsync(rig.Users, "dana", UserRole.Developer);
        var (oauth, _) = await ProvidersAsync(rig);
        var tickets = new Gitberth.Workbench.WorkbenchTickets();
        var browser = SignedIn(rig.Users.Find(dana.Id)!);
        HttpContext Signed(System.Security.Claims.ClaimsPrincipal user)
        {
            var context = Context();
            context.User = user;
            return context;
        }
        static string Url(IResult result) => Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.RedirectHttpResult>(result).Url;

        // No ticket, or one that isn't from this page for this sign-in and provider: nothing starts.
        var copied = Signed(browser);
        Assert.Equal("/account?link=ticket&provider=github#linked", Url(await SignInEndpoints.StartAsync(copied, "github", oauth, rig.Users, tickets, "1", null)));
        Assert.DoesNotContain(OAuthSignIn.CookieName, copied.Response.Headers.SetCookie.ToString());
        string Ticket(string provider, string key) =>
            tickets.Issue(Gitberth.Workbench.TicketKind.Link, "dana", "", "", new LinkTicket(dana.Id, key, provider));
        var key = browser.FindFirst(AdminAuthService.KeyClaim)!.Value;
        Assert.StartsWith("/account?link=ticket", Url(await SignInEndpoints.StartAsync(Signed(browser), "github", oauth, rig.Users, tickets, Ticket("google", key), null)));
        var another = SignedIn(rig.Users.Find(dana.Id)!);
        Assert.StartsWith("/account?link=ticket", Url(await SignInEndpoints.StartAsync(Signed(another), "github", oauth, rig.Users, tickets, Ticket("github", key), null)));

        // The account page's own ticket starts it, once.
        var ticket = Ticket("github", key);
        var page = Signed(browser);
        Assert.StartsWith("https://github.com/login/oauth/authorize?", Url(await SignInEndpoints.StartAsync(page, "github", oauth, rig.Users, tickets, ticket, null)));
        Assert.Contains(OAuthSignIn.CookieName, page.Response.Headers.SetCookie.ToString());
        Assert.StartsWith("/account?link=ticket", Url(await SignInEndpoints.StartAsync(Signed(browser), "github", oauth, rig.Users, tickets, ticket, null)));
    }

    // A link's flow finished in another sign-in (or none) linked the account to whoever started it.
    [Fact]
    public async Task A_link_is_finished_only_by_the_sign_in_that_started_it()
    {
        var rig = await StartAsync();
        var dana = await JoinAsync(rig.Users, "dana", UserRole.Developer);
        var erin = await JoinAsync(rig.Users, "erin", UserRole.Viewer);
        var (oauth, providers) = await ProvidersAsync(rig);
        var browser = SignedIn(rig.Users.Find(dana.Id)!);
        var key = browser.FindFirst(AdminAuthService.KeyClaim)!.Value;
        async Task<string> CallbackAsync(System.Security.Claims.ClaimsPrincipal? user, string who)
        {
            var (url, state, _) = await oauth.StartAsync("github", "https://gitberth.example.com/signin/github/callback", dana.Id, "/account", key);
            var context = Context();
            context.Request.Headers.Cookie = $"{OAuthSignIn.CookieName}={state}";
            if (user is not null) context.User = user;
            var result = await SignInEndpoints.CallbackAsync(context, "github", oauth, rig.Auth, new SignInSteps(), providers.Approve(url!, who), state, null);
            return Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.RedirectHttpResult>(result).Url;
        }

        Assert.Equal("/account?link=session&provider=github#linked", await CallbackAsync(SignedIn(rig.Users.Find(erin.Id)!), "mallory-gh"));
        Assert.Equal("/account?link=session&provider=github#linked", await CallbackAsync(null, "mallory-gh"));
        Assert.Equal("/account?link=session&provider=github#linked", await CallbackAsync(SignedIn(rig.Users.Find(dana.Id)!), "mallory-gh"));
        Assert.Empty(await oauth.LinkedAsync(dana.Id));
        Assert.Empty(await oauth.LinkedAsync(erin.Id));
        // The sign-in that started it finishes it.
        Assert.Equal("/account?link=linked&provider=github#linked", await CallbackAsync(browser, "dana-gh"));
        Assert.Equal("dana-gh", Assert.Single(await oauth.LinkedAsync(dana.Id)).Name);
    }

    // A password reset by an Owner or the command line is how a taken account is taken back: a GitHub account or passkey
    // the taker added kept signing them in.
    [Fact]
    public async Task A_reset_link_takes_the_users_linked_accounts_and_passkeys_with_the_old_password()
    {
        var rig = await StartAsync();
        var dana = await JoinAsync(rig.Users, "dana", UserRole.Developer);
        await using (var db = _db.CreateDbContext())
        {
            db.UserLogins.Add(new UserLogin { UserId = dana.Id, Provider = "github", Subject = "4242", Name = "mallory-gh" });
            db.UserPasskeys.Add(new UserPasskey { UserId = dana.Id, CredentialId = "cred-1", Name = "Mallory's laptop" });
            await db.SaveChangesAsync();
        }
        var link = await rig.Users.ResetLinkAsync(dana.Id, As(rig.Users.FirstOwner!));

        Assert.Null((await rig.Users.UseLinkAsync(link.Path![UserAccounts.LinkPath.Length..], null, null, null, "a-new-password-12", "10.1.1.7")).Error);

        await using (var db = _db.CreateDbContext())
        {
            Assert.Equal(0, await db.UserLogins.CountAsync(l => l.UserId == dana.Id));
            Assert.Equal(0, await db.UserPasskeys.CountAsync(k => k.UserId == dana.Id));
        }
        Assert.Contains(_audit.Entries, e => e.Action == "auth.password.reset" && e.Summary.Contains("passkey", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_command_lines_reset_takes_the_users_linked_accounts_and_passkeys_too()
    {
        var dir = Directory.CreateTempSubdirectory("gb-reset-ways-").FullName;
        try
        {
            var options = new GitberthOptions { DataDir = dir };
            var file = new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={options.DbPath}").Options;
            await using (var db = new GitberthDb(file))
            {
                await db.Database.EnsureCreatedAsync();
                db.Users.Add(new GitberthUser { UserName = "admin", NormalizedName = "admin", DisplayName = "admin", Role = UserRole.Owner, PasswordHash = AdminPassword.Hash(First) });
                db.Users.Add(new GitberthUser { UserName = "dana", NormalizedName = "dana", DisplayName = "dana", Role = UserRole.Developer, PasswordHash = AdminPassword.Hash(First) });
                await db.SaveChangesAsync();
                db.UserLogins.Add(new UserLogin { UserId = 2, Provider = "github", Subject = "4242", Name = "mallory-gh" });
                db.UserPasskeys.Add(new UserPasskey { UserId = 2, CredentialId = "cred-1", Name = "Mallory's laptop" });
                db.UserLogins.Add(new UserLogin { UserId = 1, Provider = "github", Subject = "1", Name = "the-owner" });
                await db.SaveChangesAsync();
            }
            var output = new StringWriter();
            Assert.Equal(0, await AdminAuthService.ResetAsync(options, output, new StringWriter(), "dana"));
            Assert.Contains("passkey", output.ToString());
            await using (var db = new GitberthDb(file))
            {
                Assert.Equal(0, await db.UserLogins.CountAsync(l => l.UserId == 2));
                Assert.Equal(0, await db.UserPasskeys.CountAsync(k => k.UserId == 2));
                // Nobody else's.
                Assert.Equal(1, await db.UserLogins.CountAsync(l => l.UserId == 1));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    // Twenty codes sent at the same moment each passed the lock-out's check before the first failure counted.
    [Fact]
    public async Task Codes_sent_at_the_same_moment_get_no_more_tries_than_one_after_another()
    {
        using var together = new TogetherDb();
        var users = new UserAccounts(together, _audit) { Now = () => _now };
        var twoStep = new TwoStep(together, _protector, _settings, users, _audit) { Now = () => _now };
        var auth = new AdminAuthService(_settings, new GitberthOptions { DataDir = Path.GetTempPath(), InitialAdminPassword = First }, new LoginThrottle(),
            NullLogger<AdminAuthService>.Instance, _audit, users, twoStep) { Now = () => _now };
        await auth.EnsureAdminPasswordAsync();
        var rig = new Rig(auth, users, twoStep);
        var dana = await JoinAsync(users, "dana", UserRole.Developer);
        var (key, _) = await TurnOnAsync(rig, dana);
        var steps = new SignInSteps { Now = () => _now };
        var pending = steps.Find(steps.Start(users.Find(dana.Id)!, SignInWay.Password, "/", NextStep.Code))!;
        var right = new[] { -1, 0, 1 }.Select(d => CodeAt(key, _now.AddSeconds(30 * d))).ToHashSet();
        var wrong = Enumerable.Range(0, 1000).Select(n => n.ToString("D6", System.Globalization.CultureInfo.InvariantCulture)).First(c => !right.Contains(c));

        together.Expect(20);
        var tries = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => auth.CodeStepAsync(pending, wrong, "10.1.1.6"))));
        together.Expect(0);

        Assert.Equal(SignInSteps.MaxFailures, _audit.Entries.Count(e => e.Action == "auth.signin.failed" && e.Summary.Contains("second step", StringComparison.Ordinal)));
        Assert.All(tries, t => Assert.Null(t.Check));
        Assert.True(tries.Count(t => t.Ended) >= 20 - SignInSteps.MaxFailures);
    }
}
