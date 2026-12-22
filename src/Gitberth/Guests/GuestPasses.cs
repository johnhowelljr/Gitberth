using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Gitberth.Data;
using Gitberth.Domains;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Guests;

/// <summary>How long a guest pass's address stays open.</summary>
public enum GuestOpenFor { HalfHour, Hour, Day, Always }

/// <summary>A guest pass as Settings shows it: never its key, which only its maker saw, once.</summary>
public sealed record GuestPassView(int Id, string Label, string Domain, string KeyEnd, bool OneTime, DateTime CreatedAt, DateTime? ClosesAt,
    int SignIns, DateTime? LastSignInAt, int WrongKeys, DateTime? EndedAt, string? EndReason, string? CreatedBy)
{
    /// <summary>Its address's host name: 3fa94c21.example.net.</summary>
    public string Host => $"{Label}.{Domain}";

    public string Address => $"https://{Host}";

    /// <summary>Not ended, and its address still open.</summary>
    public bool AliveAt(DateTime now) => EndedAt is null && (ClosesAt is null || ClosesAt > now);

    /// <summary>Wrong keys it takes before it ends.</summary>
    public int TriesLeft => Math.Max(0, GuestPasses.Tries - WrongKeys);

    /// <summary>A one-time pass whose key signed a guest in already: its address stays open for that guest, the key takes no one else.</summary>
    public bool UsedUp => OneTime && SignIns > 0;
}

/// <summary>A pass just made, with its key, shown this once.</summary>
public sealed record NewGuestPass(GuestPassView Pass, string Key);

/// <summary>What a key given at a pass's address did.</summary>
public enum GuestKeyResult { SignedIn, Wrong, UsedUp, Ended }

public sealed record GuestKeyAnswer(GuestKeyResult Result, GuestPassView? Pass);

/// <summary>
/// Guest passes: remote access to Gitberth's UI for someone who has a pass's key, at the pass's own address, a random
/// name of 8 hex digits under the sites' domain (https://3fa94c21.example.net). The tunnel sends that address to Gitberth
/// while the pass is alive (DomainService's sync, <see cref="TunnelRoutes.PlanGuests"/>), with a marker host that tells
/// which pass it is (<see cref="Public.MarkerHosts.Guest"/>); the sites' catch-all DNS record already covers the name.
/// There, Gitberth asks for the key (<see cref="GuestGate"/>): the right one signs the guest in as admin, until the pass
/// ends; three wrong ones end the pass. A pass ends when it's revoked, at the end of the time its address was open for,
/// or at its third wrong key; a one-time pass's key also signs no one in after its first sign-in. The key is 256 hex
/// characters (128 random bytes), shown once; Gitberth keeps its SHA-256 only.
/// </summary>
public sealed class GuestPasses(IDbContextFactory<GitberthDb> dbFactory, DomainService domains, ILogger<GuestPasses> logger,
    Audit.AuditLog? audit = null, TimeProvider? time = null)
{
    /// <summary>The wrong keys a pass takes: the last of them ends it.</summary>
    public const int Tries = 3;

    /// <summary>A key's length in hex characters (128 random bytes).</summary>
    public const int KeyLength = 256;

    /// <summary>An address's name: 8 hex digits.</summary>
    public const int LabelLength = 8;

    /// <summary>A guest's sign-in carries its pass's ID in this claim, and its address's name in <see cref="LabelClaim"/>.</summary>
    public const string Claim = "gitberth.guest";

    public const string LabelClaim = "gitberth.guest.label";

    // Ended passes stay in the list this long (the audit log keeps what happened), then go.
    internal static readonly TimeSpan KeepEnded = TimeSpan.FromDays(30);

    // One key, revocation or expiry at a time: a pass's tries are counted right.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    // The passes alive, by address name, read again a few seconds after a change (every request of a guest's asks).
    private readonly ConcurrentDictionary<string, (DateTime At, GuestPassView? Pass)> _byLabel = new(StringComparer.Ordinal);
    private static readonly TimeSpan KeepLook = TimeSpan.FromSeconds(3);

    /// <summary>Said after any change to the passes: one made, used, revoked or ended.</summary>
    public event Action? Changed;

    /// <summary>Said when a pass ends (its ID): a guest's open page with it goes back to its address, which no longer lets them in.</summary>
    public event Action<int>? Ended;

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    public static TimeSpan? Duration(GuestOpenFor openFor) => openFor switch
    {
        GuestOpenFor.HalfHour => TimeSpan.FromMinutes(30),
        GuestOpenFor.Hour => TimeSpan.FromHours(1),
        GuestOpenFor.Day => TimeSpan.FromDays(1),
        _ => null,
    };

    public static string Words(GuestOpenFor openFor) => openFor switch
    {
        GuestOpenFor.HalfHour => "for 30 minutes",
        GuestOpenFor.Hour => "for 1 hour",
        GuestOpenFor.Day => "for 1 day",
        _ => "until it's revoked",
    };

    /// <summary>Whether a sign-in is a guest's, made with a pass's key.</summary>
    public static bool IsGuest(ClaimsPrincipal? user) => user?.FindFirst(Claim) is not null;

    /// <summary>The pass a guest's sign-in was made with; null for the admin's own.</summary>
    public static int? PassIdOf(ClaimsPrincipal? user) =>
        int.TryParse(user?.FindFirst(Claim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>A guest's sign-in: as the admin's, under the password's stamp (a new password signs guests out too), with its pass.</summary>
    public static ClaimsPrincipal Principal(GuestPassView pass, string stamp) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, $"guest {pass.Label}"), new Claim(Security.AdminAuthService.StampClaim, stamp),
            new Claim(Claim, pass.Id.ToString(CultureInfo.InvariantCulture)), new Claim(LabelClaim, pass.Label),
        ], CookieAuthenticationDefaults.AuthenticationScheme));

    // The key's SHA-256, as lowercase hex.
    internal static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static GuestPassView View(GuestPass p) =>
        new(p.Id, p.Label, p.Domain, p.KeyEnd, p.OneTime, p.CreatedAt, p.ClosesAt, p.SignIns, p.LastSignInAt, p.WrongKeys, p.EndedAt, p.EndReason, p.CreatedBy);

    private void Tell(int? ended = null)
    {
        _byLabel.Clear();
        try
        {
            Changed?.Invoke();
            if (ended is int id) Ended?.Invoke(id);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogDebug(ex, "A page didn't take the news of the guest passes' change");
        }
    }

    // The tunnel's routes follow the passes; a failure there is the sync's to say (Settings › Domains), not the pass's.
    private async Task SyncAsync(CancellationToken ct)
    {
        try
        {
            await domains.SyncAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            logger.LogWarning(ex, "The tunnel's routes for the guest passes weren't brought up to date");
        }
    }

    /// <summary>
    /// A new pass: its key (256 hex characters) and its address, a free random name of 8 hex digits under the sites'
    /// default domain, open for the time chosen. Its route is made at once. Returns why it can't be made instead.
    /// </summary>
    public async Task<(NewGuestPass? Made, string? Error)> CreateAsync(bool oneTime, GuestOpenFor openFor, string? by, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.Settings);
        if (await domains.SitesDomainAsync(ct) is not { } domain)
            return (null, "Guest passes need the sites' domain: a pass's address is a name under it. Choose one in Settings › Sites first.");
        var now = Now();
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(KeyLength / 2));
        GuestPass pass;
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            string label;
            do label = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(LabelLength / 2));
            while (await db.GuestPasses.AnyAsync(g => g.Label == label, ct) || await db.Sites.AnyAsync(s => s.Name == label, ct));
            pass = new GuestPass
            {
                Label = label, Domain = domain, KeyHash = Hash(key), KeyEnd = key[^4..], OneTime = oneTime, CreatedAt = now,
                ClosesAt = Duration(openFor) is { } open ? now + open : null, CreatedBy = by,
            };
            db.GuestPasses.Add(pass);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
        audit?.Record(new Audit.AuditEntry("guest.create",
            $"Made a guest pass at https://{pass.Label}.{pass.Domain}: its key signs {(oneTime ? "a guest in once" : "guests in until the pass ends")}, and the address is open {Words(openFor)}.")
        {
            Target = pass.Label,
        });
        Tell();
        await SyncAsync(ct);
        return (new NewGuestPass(View(pass), key), null);
    }

    /// <summary>Every pass alive, newest first, then those that ended in the last 30 days.</summary>
    public async Task<IReadOnlyList<GuestPassView>> ListAsync(CancellationToken ct = default)
    {
        var now = Now();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.GuestPasses.AsNoTracking().ToListAsync(ct);
        return rows.Select(View).OrderByDescending(p => p.AliveAt(now)).ThenByDescending(p => p.EndedAt ?? p.CreatedAt).ThenByDescending(p => p.Id).ToList();
    }

    /// <summary>The pass alive at this address name; null when there's none (never one, or it ended).</summary>
    public async Task<GuestPassView?> LiveAsync(string label, CancellationToken ct = default)
    {
        var now = Now();
        if (_byLabel.TryGetValue(label, out var seen) && now - seen.At < KeepLook) return seen.Pass is { } kept && kept.AliveAt(now) ? kept : null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.GuestPasses.AsNoTracking().FirstOrDefaultAsync(g => g.Label == label, ct);
        var pass = row is null ? null : View(row);
        _byLabel[label] = (now, pass);
        return pass is not null && pass.AliveAt(now) ? pass : null;
    }

    /// <summary>Whether a sign-in may go on: the admin's own always; a guest's while its pass is alive.</summary>
    public async Task<bool> AllowsAsync(ClaimsPrincipal user, CancellationToken ct = default)
    {
        if (!IsGuest(user)) return true;
        if (PassIdOf(user) is not int id || user.FindFirst(LabelClaim)?.Value is not { Length: > 0 } label) return false;
        return await LiveAsync(label, ct) is { } pass && pass.Id == id;
    }

    /// <summary>
    /// A key given at a pass's address: the right one signs a guest in (once, for a one-time pass); a wrong one is
    /// counted, and the third ends the pass and its address. Every one is in the audit log, with where it came from.
    /// </summary>
    public async Task<GuestKeyAnswer> TryKeyAsync(string label, string? key, string? from, CancellationToken ct = default)
    {
        GuestKeyAnswer answer;
        int? ended = null;
        await _gate.WaitAsync(ct);
        try
        {
            var now = Now();
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var pass = await db.GuestPasses.FirstOrDefaultAsync(g => g.Label == label, ct);
            if (pass is null || !View(pass).AliveAt(now)) return new GuestKeyAnswer(GuestKeyResult.Ended, null);
            var where = from is { Length: > 0 } ip ? $" from {ip}" : "";
            var given = (key ?? "").Trim().ToLowerInvariant();
            var right = given.Length == KeyLength && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(Hash(given)), Convert.FromHexString(pass.KeyHash));
            if (right && pass.OneTime && pass.SignIns > 0)
            {
                audit?.Record(new Audit.AuditEntry("guest.signin", $"Refused the used key of the one-time guest pass {label}{where}.")
                {
                    Target = label, Outcome = Audit.AuditOutcome.Denied, Actor = Audit.AuditActor.User($"guest {label}", from),
                });
                return new GuestKeyAnswer(GuestKeyResult.UsedUp, View(pass));
            }
            if (right)
            {
                pass.SignIns++;
                pass.LastSignInAt = now;
                await db.SaveChangesAsync(ct);
                audit?.Record(new Audit.AuditEntry("guest.signin", $"A guest signed in with the guest pass {label}{where}.")
                {
                    Target = label, Actor = Audit.AuditActor.User($"guest {label}", from),
                });
                answer = new GuestKeyAnswer(GuestKeyResult.SignedIn, View(pass));
            }
            else
            {
                pass.WrongKeys++;
                if (pass.WrongKeys >= Tries)
                {
                    (pass.EndedAt, pass.EndReason) = (now, "three wrong keys");
                    ended = pass.Id;
                }
                await db.SaveChangesAsync(ct);
                audit?.Record(new Audit.AuditEntry(ended is null ? "guest.wrongkey" : "guest.end", ended is null
                    ? $"A wrong key for the guest pass {label}{where}: {View(pass).TriesLeft} more and it ends."
                    : $"Ended the guest pass {label} and its address: three wrong keys, the last{where}.")
                {
                    Target = label, Outcome = Audit.AuditOutcome.Denied, Actor = Audit.AuditActor.User($"guest {label}", from),
                });
                answer = new GuestKeyAnswer(ended is null ? GuestKeyResult.Wrong : GuestKeyResult.Ended, View(pass));
            }
        }
        finally
        {
            _gate.Release();
        }
        Tell(ended);
        if (ended is not null) await SyncAsync(ct);
        return answer;
    }

    /// <summary>A pass ends now: its key signs no one in, a guest signed in with it is signed out, and its address goes. Returns why it can't, or null.</summary>
    public async Task<string?> RevokeAsync(int id, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.Settings);
        string label;
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var pass = await db.GuestPasses.FirstOrDefaultAsync(g => g.Id == id, ct);
            if (pass is null) return "That guest pass isn't there any more.";
            if (pass.EndedAt is not null) return null;
            (pass.EndedAt, pass.EndReason) = (Now(), "revoked");
            await db.SaveChangesAsync(ct);
            label = pass.Label;
        }
        finally
        {
            _gate.Release();
        }
        audit?.Record(new Audit.AuditEntry("guest.revoke", $"Revoked the guest pass {label}: its address and key no longer let anyone in.") { Target = label });
        Tell(id);
        await SyncAsync(ct);
        return null;
    }

    /// <summary>
    /// The keeper's pass: each pass whose address's time is up ends (by Gitberth, in the audit log), and its route goes;
    /// passes that ended over 30 days ago leave the list. Returns how many ended.
    /// </summary>
    public async Task<int> ExpireAsync(CancellationToken ct = default)
    {
        List<GuestPass> due;
        await _gate.WaitAsync(ct);
        try
        {
            var now = Now();
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            due = await db.GuestPasses.Where(g => g.EndedAt == null && g.ClosesAt != null && g.ClosesAt <= now).ToListAsync(ct);
            foreach (var pass in due) (pass.EndedAt, pass.EndReason) = (pass.ClosesAt, "its time was up");
            var old = now - KeepEnded;
            db.GuestPasses.RemoveRange(await db.GuestPasses.Where(g => g.EndedAt != null && g.EndedAt < old).ToListAsync(ct));
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
        foreach (var pass in due)
        {
            audit?.Record(new Audit.AuditEntry("guest.end", $"Ended the guest pass {pass.Label}: the time its address was open for was up.")
            {
                Target = pass.Label, Actor = Audit.AuditActor.Gitberth,
            });
            Tell(pass.Id);
        }
        if (due.Count > 0) await SyncAsync(ct);
        return due.Count;
    }
}

/// <summary>
/// A guest's page, booted: the pass it was signed in with ended. Thrown in that page's live connection on the server, which
/// ends it, so the page loads again at its address, which no longer lets it in.
/// </summary>
public sealed class GuestPassEndedException(int passId) : Exception($"The guest pass {passId} this page was signed in with ended, so its connection ended too.");

/// <summary>Ends the guest passes whose time is up, every 30 seconds.</summary>
public sealed class GuestKeeper(GuestPasses passes, ILogger<GuestKeeper> logger) : BackgroundService
{
    internal static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await passes.ExpireAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The guest passes' keeper failed");
            }
            try
            {
                await Task.Delay(Every, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
