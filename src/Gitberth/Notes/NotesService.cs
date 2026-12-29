using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Security;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Notes;

/// <summary>
/// An app's Notes tab: what somebody wrote about it, and what's needed to sign in to it, which would otherwise be gone with
/// the terminal, the log or the chat it was shown in. A person writes it, an AI agent that sets an app up saves what it made
/// (save_app_notes), and what an app prints when it starts is saved by itself (<see cref="SignInWatcher"/>). It's kept
/// encrypted with the app's row, so backups and restores carry it, and it's shown to those who may see secrets. The audit
/// log and the app's Activity name what was saved, never its value.
/// </summary>
public sealed class NotesService(IDbContextFactory<GitberthDb> dbFactory, SecretProtector protector, ILogger<NotesService> logger,
    Lazy<AppCatalog>? catalog = null, AuditLog? audit = null, ActivityLog? activity = null)
{
    public const int MaxText = 20_000;
    public const int MaxDetails = 50;
    public const int MaxLabel = 80;
    public const int MaxValue = 8_000;

    // How many deleted values are remembered (AppNotes.Dismissed), the newest first.
    private const int MaxDismissed = 100;

    // One change of an app's notes at a time: each reads them all, changes them and writes them all.
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _gates = new();

    /// <summary>Raised with the app's ID after its notes changed, for open pages.</summary>
    public event Action<int>? Changed;

    // ---- Reading ----

    /// <summary>
    /// The app's notes; none for a container Gitberth keeps nothing about yet. Null when they can't be decrypted: Gitberth's
    /// key ring isn't the one they were written with.
    /// </summary>
    /// <exception cref="RightsException">The person acting may not see secrets.</exception>
    public async Task<AppNotes?> ReadAsync(int? appId, CancellationToken ct = default)
    {
        Rights.Demand(Act.SeeSecrets);
        if (appId is not int id) return AppNotes.None;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return Open(await db.Apps.AsNoTracking().Where(a => a.Id == id).Select(a => a.NotesProtected).FirstOrDefaultAsync(ct));
    }

    private AppNotes? Open(string? stored) =>
        stored is not { Length: > 0 } ? AppNotes.None : protector.TryUnprotect(stored) is { Length: > 0 } json ? AppNotes.Read(json) : null;

    // ---- A person's changes ----

    /// <summary>Saves the text of the app's notes.</summary>
    /// <param name="key">The app's key; a container Gitberth keeps nothing about yet gets its record first.</param>
    /// <param name="before">
    /// The text the edit began from. What was added at the end meanwhile (an agent's) is kept after the new text; any other
    /// change made meanwhile refuses this one rather than being lost.
    /// </param>
    public Task<NotesOutcome> SaveTextAsync(string key, string text, string? before = null, CancellationToken ct = default)
    {
        var clean = Clean(text);
        return ChangeAsync(key, (app, notes) =>
        {
            var next = clean;
            if (before is not null && Clean(before) is var from && from != notes.Text)
            {
                if (!notes.Text.StartsWith(from, StringComparison.Ordinal))
                    return Refuse("Somebody else changed these notes while you were editing. Copy what you wrote, close the editor, and add it to theirs.");
                next = Joined(clean, notes.Text[from.Length..]);
            }
            if (TextProblem(next) is { } problem) return Refuse(problem);
            return next == notes.Text ? Nothing("Nothing changed.")
                : new(notes with { Text = next }, "Saved the notes.", "app.notes.changed", $"Changed {app.Name}'s notes.",
                    [new("Text", Characters(notes.Text), Characters(next))]);
        }, ct);
    }

    /// <summary>Adds a sign-in detail, or changes the one with <paramref name="id"/>. One changed by hand is the person's from then on.</summary>
    public Task<NotesOutcome> SaveDetailAsync(string key, string? id, DetailInput input, CancellationToken ct = default) =>
        ChangeAsync(key, (app, notes) =>
        {
            if (Checked(input, out var detail) is { } problem) return Refuse(problem);
            if (id is null)
            {
                return notes.Details.Count >= MaxDetails ? Refuse(TooMany)
                    : new(notes with { Details = [.. notes.Details, Made(detail)] }, $"Saved {detail.Label}.", "app.notes.detail.added",
                        $"Saved {detail.Label} in {app.Name}'s notes.") { Target = detail.Label };
            }
            if (notes.Details.FirstOrDefault(d => d.Id == id) is not { } old) return Refuse("That one is gone: it was deleted meanwhile.");
            if (old.Label == detail.Label && old.Value == detail.Value && old.Secret == detail.Secret) return Nothing("Nothing changed.");
            var changed = Made(detail) with { Id = old.Id, Service = old.Service };
            return new(notes with { Details = Replaced(notes.Details, old, changed), Dismissed = Dismissing(notes, old, changed.Value) },
                $"Saved {detail.Label}.", "app.notes.detail.changed", $"Changed {old.Label} in {app.Name}'s notes.",
                [
                    .. old.Label == detail.Label ? Array.Empty<AuditChange>() : [new("Name", old.Label, detail.Label)],
                    .. old.Value == detail.Value ? Array.Empty<AuditChange>() : [new("Value", Masking.Mask, Masking.Mask)],
                    .. old.Secret == detail.Secret ? Array.Empty<AuditChange>() : [new("Hidden", old.Secret ? "yes" : "no", detail.Secret ? "yes" : "no")],
                ]) { Target = detail.Label };
        }, ct);

    /// <summary>Deletes a sign-in detail. A value from the app's output doesn't come back when the app prints it again.</summary>
    public Task<NotesOutcome> RemoveDetailAsync(string key, string id, CancellationToken ct = default) =>
        ChangeAsync(key, (app, notes) => notes.Details.FirstOrDefault(d => d.Id == id) is { } old
            ? new(notes with { Details = [.. notes.Details.Where(d => d.Id != id)], Dismissed = Dismissing(notes, old, null) },
                $"Deleted {old.Label}.", "app.notes.detail.removed", $"Deleted {old.Label} from {app.Name}'s notes.") { Target = old.Label }
            : Nothing("It's gone already."), ct);

    /// <summary>Lets go of notes that can't be decrypted any more, so new ones can be written. Notes that can be read stay.</summary>
    public async Task<NotesOutcome> StartOverAsync(int appId, CancellationToken ct = default)
    {
        Rights.Demand(Act.ChangeApps);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId, ct) is not { } app) return new(false, "That app isn't in Gitberth any more.");
        if (Open(app.NotesProtected) is not null) return new(false, $"{app.Name}'s notes can be read: nothing was deleted.");
        await db.Apps.Where(a => a.Id == appId && a.NotesProtected == app.NotesProtected).ExecuteUpdateAsync(s => s.SetProperty(a => a.NotesProtected, (string?)null), ct).InPlainWords();
        audit?.Record(new AuditEntry("app.notes.removed", $"Deleted {app.Name}'s notes, which couldn't be decrypted any more.") { AppId = app.Id, AppName = app.Name, Container = app.ContainerName });
        Changed?.Invoke(appId);
        return new(true, "The notes are empty now.");
    }

    // ---- An agent's ----

    /// <summary>
    /// What an agent or a script saves in one go: details, each in the place of the one it saved before under the same name,
    /// and text, after what's there or instead of it (<paramref name="replaceText"/>). All of it or nothing.
    /// </summary>
    public Task<NotesOutcome> SaveAsync(string key, IReadOnlyList<DetailInput> details, string? text, bool replaceText, CancellationToken ct = default) =>
        ChangeAsync(key, (app, notes) =>
        {
            var list = notes.Details.ToList();
            var dismissed = notes.Dismissed;
            var saved = new List<string>();
            foreach (var input in details)
            {
                if (Checked(input, out var detail) is { } problem) return Refuse(problem);
                saved.Add(detail.Label);
                // A name is one thing in an app's notes, whoever saved it first: a new value takes the old one's place.
                var at = list.FindIndex(d => d.Label.Equals(detail.Label, StringComparison.OrdinalIgnoreCase));
                if (at < 0) list.Add(Made(detail));
                else if (list[at].Value != detail.Value || list[at].Secret != detail.Secret)
                {
                    dismissed = Dismissing(notes with { Dismissed = dismissed }, list[at], detail.Value);
                    list[at] = Made(detail) with { Id = list[at].Id };
                }
            }
            if (list.Count > MaxDetails) return Refuse(TooMany);
            var next = text is null ? notes.Text : replaceText ? Clean(text) : Added(notes.Text, Clean(text));
            if (TextProblem(next) is { } tooLong) return Refuse(tooLong);
            var textChanged = next != notes.Text;
            if (!textChanged && list.SequenceEqual(notes.Details)) return Nothing("They were there already: nothing changed.");
            var what = Names([.. saved.Distinct(StringComparer.OrdinalIgnoreCase), .. textChanged ? ["the text"] : Array.Empty<string>()]);
            return new(notes with { Text = next, Details = list, Dismissed = dismissed }, $"Saved {what}.", "app.notes.changed", $"Saved {what} in {app.Name}'s notes.",
                textChanged ? [new("Text", Characters(notes.Text), Characters(next))] : null);
        }, ct);

    // ---- The app's own output ----

    /// <summary>
    /// Saves what an app printed at its start (<see cref="SignInReader"/>), for nobody: a newer value takes the place of the
    /// one found before under the same name. What's in its variables already, what the notes have already, and what somebody
    /// deleted or changed here is left out. Only for an app with a record, and never a preview: what a preview prints is its own.
    /// </summary>
    public async Task<bool> SaveFoundAsync(Logs.LogSource source, IReadOnlyList<FoundDetail> found, CancellationToken ct = default)
    {
        AppDefinition? row;
        string? service = null;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var apps = db.Apps.AsNoTracking().Include(a => a.EnvVars);
            if (source.Key.StartsWith("app:", StringComparison.Ordinal))
            {
                row = await apps.FirstOrDefaultAsync(a => a.Slug == source.App, ct);
                if (source.Key.IndexOf('/', StringComparison.Ordinal) is > 0 and var at) service = source.Key[(at + 1)..];
            }
            else row = await apps.FirstOrDefaultAsync(a => a.Container == source.Container, ct);
        }
        if (row is null || row.IsPreview) return false;
        if (service == row.WebService) service = null;
        var known = row.EnvVars.Select(v => protector.TryUnprotect(v.ProtectedValue)).ToHashSet(StringComparer.Ordinal);
        if (!row.Deployed && catalog is not null && await catalog.Value.SnapshotAsync(row.Id, ct) is { } snapshot)
            known.UnionWith(snapshot.Settings.Env.Select(e => e.Value));

        var labels = new List<string>();
        var outcome = await ChangeAsync(row, (app, notes) =>
        {
            var list = notes.Details.ToList();
            foreach (var f in found)
            {
                if (known.Contains(f.Value) || list.Any(d => d.Value == f.Value && d.Secret == f.Secret) || notes.Dismissed.Contains(AppNotes.HashOf(f.Value))) continue;
                var detail = new NoteDetail(NewId(), f.Label, f.Value, f.Secret, NoteSource.Output, DateTime.UtcNow) { Service = service };
                var at = list.FindIndex(d => d.Source == NoteSource.Output && d.Label == f.Label && d.Service == service);
                if (at >= 0) list[at] = detail with { Id = list[at].Id };
                else if (list.Count < MaxDetails) list.Add(detail);
                else continue;
                labels.Add(f.Label);
            }
            return labels.Count == 0 ? Nothing("")
                : new(notes with { Details = list }, "", "app.notes.found", $"Saved {Names(labels)} from {app.Name}'s output in its notes.")
                {
                    Target = string.Join(", ", labels), Actor = AuditActor.Gitberth,
                };
        }, ct);
        if (!outcome.Ok || labels.Count == 0) return false;
        logger.LogInformation("Saved {Labels} from the output of {Container} in {App}'s notes", string.Join(", ", labels), source.Container, row.Name);
        if (activity is not null)
            await activity.AddAsync(row.ContainerName, row.Id, ActivityKind.Settings, $"Saved {Names(labels)} from its output on its Notes tab.", ct: ct);
        return true;
    }

    // ---- One change ----

    // What a change makes of the notes: the new ones, with what's said and recorded about it; or none, and why.
    private sealed record Change(AppNotes? Notes, string Message, string Action = "", string Summary = "", IReadOnlyList<AuditChange>? Changes = null)
    {
        public bool Refused { get; init; }
        public string? Target { get; init; }
        public AuditActor? Actor { get; init; }
    }

    private static Change Refuse(string why) => new(null, why) { Refused = true };
    private static Change Nothing(string message) => new(null, message);

    private async Task<NotesOutcome> ChangeAsync(string key, Func<AppDefinition, AppNotes, Change> change, CancellationToken ct)
    {
        Rights.Demand(Act.ChangeApps);
        Rights.Demand(Act.SeeSecrets);
        AppDefinition app;
        try
        {
            app = await AppOfAsync(key, ct);
        }
        catch (InvalidOperationException ex)
        {
            return new(false, ex.Message);
        }
        if (app.IsPreview) return new(false, $"{app.Name} is a preview, which has no notes of its own: write them on its app's Notes tab.");
        return await ChangeAsync(app, change, ct);
    }

    private async Task<NotesOutcome> ChangeAsync(AppDefinition app, Func<AppDefinition, AppNotes, Change> change, CancellationToken ct)
    {
        Change done;
        var gate = _gates.GetOrAdd(app.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var stored = await db.Apps.AsNoTracking().Where(a => a.Id == app.Id).Select(a => a.NotesProtected).FirstOrDefaultAsync(ct);
            // Written over, they'd be gone for good: with the right key ring back, they can be read again.
            if (Open(stored) is not { } notes) return new(false, Unreadable(app.Name));
            done = change(app, notes);
            if (done.Notes is not { } next) return new(!done.Refused, done.Message);
            next = next with { Dismissed = [.. next.Dismissed.Take(MaxDismissed)] };
            var sealedNotes = next.Empty && next.Dismissed.Count == 0 ? null : protector.Protect(next.Write());
            // This column alone: a deploy under way keeps the rest of the row to itself.
            if (await db.Apps.Where(a => a.Id == app.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.NotesProtected, sealedNotes), ct).InPlainWords() == 0)
                return new(false, $"{app.Name} isn't in Gitberth any more.");
        }
        finally
        {
            gate.Release();
        }
        audit?.Record(new AuditEntry(done.Action, done.Summary)
        {
            AppId = app.Id, AppName = app.Name, Container = app.ContainerName, Target = done.Target, Changes = done.Changes, Actor = done.Actor,
        });
        Changed?.Invoke(app.Id);
        return new(true, done.Message);
    }

    /// <summary>What's said about notes that can't be decrypted.</summary>
    public static string Unreadable(string app) =>
        $"{app}'s notes can't be read: they were encrypted with a key that isn't in Gitberth's data folder any more (/data/keys). With that folder back, they can.";

    // The app's row, made when Gitberth keeps nothing about the container yet, as any first edit does.
    private async Task<AppDefinition> AppOfAsync(string key, CancellationToken ct)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var slug = key.StartsWith("gb-", StringComparison.Ordinal) ? key[3..] : null;
            if (await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Container == key || (a.Container == null && slug != null && a.Slug == slug), ct) is { } row)
                return row;
        }
        if (catalog is null) throw new InvalidOperationException($"There's no app called {key}.");
        return await catalog.Value.AdoptAsync(key, ct);
    }

    // ---- What's saved ----

    // Why a detail can't be saved; null when it can, with it as it's kept.
    private static string? Checked(DetailInput input, out DetailInput clean)
    {
        var value = Clean(input.Value ?? "").Trim();
        clean = new DetailInput(string.Join(' ', (input.Label ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), value, input.Secret);
        if (clean.Label.Length == 0) return "Give it a name, like Password or Sign-in key.";
        if (clean.Label.Length > MaxLabel) return $"Keep its name to {MaxLabel} characters.";
        if (value.Length == 0) return $"{clean.Label} has no value.";
        return value.Length > MaxValue ? $"Keep {clean.Label} to {MaxValue.ToString("N0", CultureInfo.InvariantCulture)} characters." : null;
    }

    private static string? TextProblem(string text) =>
        text.Length > MaxText ? $"Keep the notes to {MaxText.ToString("N0", CultureInfo.InvariantCulture)} characters: these are {text.Length.ToString("N0", CultureInfo.InvariantCulture)}." : null;

    private static readonly string TooMany = $"An app keeps at most {MaxDetails} sign-in details: delete one it doesn't need.";

    private static NoteDetail Made(DetailInput input)
    {
        var actor = AuditScope.Current;
        return new NoteDetail(NewId(), input.Label, input.Value, input.Secret, actor.Kind == AuditActorKind.ApiToken ? NoteSource.Agent : NoteSource.Person, DateTime.UtcNow)
        {
            By = AuditScope.IsSet ? actor.Name : null,
        };
    }

    private static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    private static IReadOnlyList<NoteDetail> Replaced(IReadOnlyList<NoteDetail> details, NoteDetail old, NoteDetail now) =>
        [.. details.Select(d => d.Id == old.Id ? now : d)];

    // A value from the app's output that's gone from the notes now is remembered, so it doesn't come back.
    private static IReadOnlyList<string> Dismissing(AppNotes notes, NoteDetail old, string? now) =>
        old.Source != NoteSource.Output || old.Value == now ? notes.Dismissed : [AppNotes.HashOf(old.Value), .. notes.Dismissed];

    // Line ends as Markdown reads them, without the characters no text has.
    private static string Clean(string text) =>
        new string([.. text.ReplaceLineEndings("\n").Where(c => c is '\n' or '\t' || !char.IsControl(c))]).TrimEnd();

    private static string Joined(string text, string more) => text.Length == 0 ? more.TrimStart('\n') : text + more;

    // Text added after what's there, a paragraph of its own; the same text isn't added twice.
    private static string Added(string text, string more) =>
        more.Length == 0 || text.Contains(more, StringComparison.Ordinal) ? text : text.Length == 0 ? more : $"{text}\n\n{more}";

    private static string Characters(string text) => text.Length == 1 ? "1 character" : $"{text.Length.ToString("N0", CultureInfo.InvariantCulture)} characters";

    // "Password", "User name and Password", "User name, Password and the text".
    private static string Names(IReadOnlyList<string> names) =>
        names.Count <= 1 ? names.FirstOrDefault() ?? "" : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";
}
