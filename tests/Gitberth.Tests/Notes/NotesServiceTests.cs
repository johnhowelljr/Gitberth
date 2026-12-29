using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Logs;
using Gitberth.Notes;
using Gitberth.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Notes;

/// <summary>An app's notes: kept encrypted, for those who may see secrets, with every change recorded and no value ever in a log.</summary>
public sealed class NotesServiceTests : IDisposable
{
    private const string Key = "ej_3kXbQ9vT2mZc7RpL";
    private readonly AppsRig _rig = new();
    private readonly AuditLog _audit = new();
    private readonly NotesService _notes;

    public NotesServiceTests() => _notes = Service(_rig.Protector);

    public void Dispose() => _rig.Dispose();

    private NotesService Service(SecretProtector protector) =>
        new(_rig.Db, protector, NullLogger<NotesService>.Instance, new Lazy<Gitberth.Apps.AppCatalog>(() => _rig.Catalog), _audit, _rig.Activity);

    private async Task<string?> StoredAsync(int id)
    {
        await using var db = _rig.Db.CreateDbContext();
        return await db.Apps.Where(a => a.Id == id).Select(a => a.NotesProtected).SingleAsync();
    }

    private async Task<string> DetailsAsync(int? id = null) =>
        string.Join(" | ", (await _notes.ReadAsync(id ?? _rig.OrbId))!.Details.Select(d => $"{d.Label}={d.Value} ({d.Source}{(d.By is { } by ? " " + by : "")}{(d.Service is { } s ? " in " + s : "")})"));

    // Everything recorded about a change, to look for a value that mustn't be there.
    private string Recorded() => string.Join('\n', _audit.Entries.Select(e => $"{e.Action} {e.Summary} {e.Target} {string.Join(' ', e.Changes)}"));

    private static LogSource Orb => new("app:orb", "orb", "gb-orb");

    [Fact]
    public async Task What_a_person_saves_is_encrypted_recorded_without_its_value_and_read_back()
    {
        var changed = new List<int>();
        _notes.Changed += changed.Add;
        using var _ = AuditScope.Begin(new AuditActor(AuditActorKind.User, "alice", AuditVia.UI));

        var saved = await _notes.SaveDetailAsync("gb-orb", null, new DetailInput("  Sign-in   key ", $" {Key}\r\n"));
        Assert.Equal((true, "Saved Sign-in key."), (saved.Ok, saved.Message));
        var text = await _notes.SaveTextAsync("gb-orb", "A new key: `node cli.mjs key admin`\r\n\0", "");
        Assert.Equal((true, "Saved the notes."), (text.Ok, text.Message));

        var notes = (await _notes.ReadAsync(_rig.OrbId))!;
        var detail = Assert.Single(notes.Details);
        Assert.Equal(("Sign-in key", Key, true, NoteSource.Person, "alice"), (detail.Label, detail.Value, detail.Secret, detail.Source, detail.By));
        Assert.Equal("A new key: `node cli.mjs key admin`", notes.Text);
        Assert.Equal([_rig.OrbId, _rig.OrbId], changed);

        var stored = await StoredAsync(_rig.OrbId);
        Assert.DoesNotContain(Key, stored);
        Assert.DoesNotContain("cli.mjs", stored);
        Assert.Equal(["app.notes.detail.added", "app.notes.changed"], _audit.Entries.Select(e => e.Action));
        Assert.All(_audit.Entries, e => Assert.Equal(("alice", _rig.OrbId, "gb-orb"), (e.Actor.Name, e.AppId, e.Container)));
        Assert.DoesNotContain(Key, Recorded());
        Assert.DoesNotContain("cli.mjs", Recorded());
        // Nor in what a log line or an error would print of them.
        Assert.DoesNotContain(Key, $"{notes} {detail} {new DetailInput("Sign-in key", Key)}");
    }

    [Fact]
    public async Task A_detail_is_changed_and_deleted_and_whats_wrong_with_one_is_said()
    {
        await _notes.SaveDetailAsync("gb-orb", null, new DetailInput("Password", "one"));
        var id = (await _notes.ReadAsync(_rig.OrbId))!.Details[0].Id;

        Assert.Equal("Saved Admin password.", (await _notes.SaveDetailAsync("gb-orb", id, new DetailInput("Admin password", "two", Secret: false))).Message);
        var changed = Assert.Single((await _notes.ReadAsync(_rig.OrbId))!.Details);
        Assert.Equal((id, "Admin password", "two", false), (changed.Id, changed.Label, changed.Value, changed.Secret));
        Assert.Equal(["Name", "Value", "Hidden"], _audit.Entries[^1].Changes.Select(c => c.Field));
        Assert.DoesNotContain("two", Recorded());
        Assert.Equal((true, "Nothing changed."), Outcome(await _notes.SaveDetailAsync("gb-orb", id, new DetailInput("Admin password", "two", Secret: false))));

        Assert.Equal((false, "That one is gone: it was deleted meanwhile."), Outcome(await _notes.SaveDetailAsync("gb-orb", "gone", new DetailInput("Password", "x"))));
        Assert.Equal((false, "Give it a name, like Password or Sign-in key."), Outcome(await _notes.SaveDetailAsync("gb-orb", null, new DetailInput(" ", "x"))));
        Assert.Equal((false, "Keep its name to 80 characters."), Outcome(await _notes.SaveDetailAsync("gb-orb", null, new DetailInput(new string('n', 81), "x"))));
        Assert.Equal((false, "Password has no value."), Outcome(await _notes.SaveDetailAsync("gb-orb", null, new DetailInput("Password", " \n"))));
        Assert.Equal((false, "Keep Password to 8,000 characters."), Outcome(await _notes.SaveDetailAsync("gb-orb", null, new DetailInput("Password", new string('v', 8001)))));
        Assert.Equal((false, "Keep the notes to 20,000 characters: these are 20,001."), Outcome(await _notes.SaveTextAsync("gb-orb", new string('t', 20_001))));

        var before = _audit.Entries.Count;
        Assert.Equal((true, "Deleted Admin password."), Outcome(await _notes.RemoveDetailAsync("gb-orb", id)));
        Assert.Equal((true, "It's gone already."), Outcome(await _notes.RemoveDetailAsync("gb-orb", id)));
        Assert.Equal(before + 1, _audit.Entries.Count);
        // Nothing left: nothing kept.
        Assert.Null(await StoredAsync(_rig.OrbId));
    }

    private static (bool, string) Outcome(NotesOutcome o) => (o.Ok, o.Message);

    [Fact]
    public async Task An_app_keeps_at_most_fifty_details()
    {
        await _notes.SaveAsync("gb-orb", [.. Enumerable.Range(1, 50).Select(i => new DetailInput($"Key {i}", $"v{i}"))], null, replaceText: false);
        Assert.Equal((false, "An app keeps at most 50 sign-in details: delete one it doesn't need."), Outcome(await _notes.SaveDetailAsync("gb-orb", null, new DetailInput("One more", "x"))));
        Assert.Equal((false, "An app keeps at most 50 sign-in details: delete one it doesn't need."), Outcome(await _notes.SaveAsync("gb-orb", [new DetailInput("One more", "x")], "text", false)));
        var notes = (await _notes.ReadAsync(_rig.OrbId))!;
        Assert.Equal((50, ""), (notes.Details.Count, notes.Text));
        // One found in its output waits for room too.
        Assert.False(await _notes.SaveFoundAsync(Orb, [new FoundDetail("Password", "x7Kq29Lm")]));
    }

    [Fact]
    public async Task Text_an_agent_adds_while_somebody_writes_is_kept_and_any_other_change_refuses_the_save()
    {
        await _notes.SaveTextAsync("gb-orb", "Made for the shop.");
        await _notes.SaveAsync("gb-orb", [], "Backups run at 3.", replaceText: false);
        Assert.Equal("Made for the shop.\n\nBackups run at 3.", (await _notes.ReadAsync(_rig.OrbId))!.Text);

        Assert.True((await _notes.SaveTextAsync("gb-orb", "Made for the shop, by hand.", before: "Made for the shop.")).Ok);
        Assert.Equal("Made for the shop, by hand.\n\nBackups run at 3.", (await _notes.ReadAsync(_rig.OrbId))!.Text);

        var refused = await _notes.SaveTextAsync("gb-orb", "Mine", before: "Made for the shop.");
        Assert.Equal((false, "Somebody else changed these notes while you were editing. Copy what you wrote, close the editor, and add it to theirs."), Outcome(refused));
        Assert.Equal("Made for the shop, by hand.\n\nBackups run at 3.", (await _notes.ReadAsync(_rig.OrbId))!.Text);

        // Begun from nothing, and an agent wrote first: both stay.
        await _notes.SaveTextAsync("gb-kanban", "An agent's.");
        Assert.True((await _notes.SaveTextAsync("gb-kanban", "Mine.", before: "")).Ok);
        Assert.Contains("Mine.", (await _notes.ReadAsync(_rig.KanbanId))!.Text);
        Assert.Contains("An agent's.", (await _notes.ReadAsync(_rig.KanbanId))!.Text);
        Assert.Equal((true, "Nothing changed."), Outcome(await _notes.SaveTextAsync("gb-orb", "Made for the shop, by hand.\n\nBackups run at 3.")));
    }

    [Fact]
    public async Task An_agents_details_take_the_place_of_the_ones_with_the_same_name_all_of_them_or_none()
    {
        await _notes.SaveDetailAsync("gb-orb", null, new DetailInput("Password", "old"));
        using var _ = AuditScope.Begin(new AuditActor(AuditActorKind.ApiToken, "ci-agent", AuditVia.Api));

        var saved = await _notes.SaveAsync("gb-orb", [new("User name", "admin", Secret: false), new("password", "new")], "Sign in at /admin.", replaceText: false);
        Assert.Equal((true, "Saved User name, password and the text."), Outcome(saved));
        Assert.Equal("password=new (Agent ci-agent) | User name=admin (Agent ci-agent)", await DetailsAsync());
        Assert.DoesNotContain("new", _audit.Entries[^1].Summary);

        // The same again: nothing's written twice.
        Assert.Equal((true, "They were there already: nothing changed."), Outcome(await _notes.SaveAsync("gb-orb", [new("User name", "admin", Secret: false)], "Sign in at /admin.", replaceText: false)));
        // One that can't be saved: none of them is.
        Assert.False((await _notes.SaveAsync("gb-orb", [new("Token", "t"), new("Key", "")], "More.", replaceText: false)).Ok);
        Assert.Equal("password=new (Agent ci-agent) | User name=admin (Agent ci-agent)", await DetailsAsync());
        Assert.True((await _notes.SaveAsync("gb-orb", [], "Only this.", replaceText: true)).Ok);
        Assert.Equal("Only this.", (await _notes.ReadAsync(_rig.OrbId))!.Text);
    }

    [Fact]
    public async Task What_an_app_prints_is_saved_once_newer_values_replace_it_and_a_deleted_one_doesnt_come_back()
    {
        FoundDetail[] first = [new("User name", "admin", Secret: false), new("Password", "x7Kq29Lm")];
        Assert.True(await _notes.SaveFoundAsync(Orb, first));
        Assert.Equal("User name=admin (Output) | Password=x7Kq29Lm (Output)", await DetailsAsync());
        var entry = _audit.Entries[^1];
        Assert.Equal(("app.notes.found", "Saved User name and Password from orb's output in its notes.", AuditActorKind.Gitberth), (entry.Action, entry.Summary, entry.Actor.Kind));
        Assert.DoesNotContain("x7Kq29Lm", Recorded());
        Assert.Contains(await _rig.Activity.ForAsync("gb-orb", _rig.OrbId, 10), a => a.Text == "Saved User name and Password from its output on its Notes tab.");

        // The same at its next start: nothing new. Then it made another.
        Assert.False(await _notes.SaveFoundAsync(Orb, first));
        Assert.True(await _notes.SaveFoundAsync(Orb, [new("Password", "p4Wz81Tn")]));
        Assert.Equal("User name=admin (Output) | Password=p4Wz81Tn (Output)", await DetailsAsync());

        // Deleted here, or changed: the app printing it again doesn't bring it back.
        var password = (await _notes.ReadAsync(_rig.OrbId))!.Details[1].Id;
        await _notes.RemoveDetailAsync("gb-orb", password);
        Assert.False(await _notes.SaveFoundAsync(Orb, [new("Password", "p4Wz81Tn")]));
        await _notes.SaveDetailAsync("gb-orb", (await _notes.ReadAsync(_rig.OrbId))!.Details[0].Id, new DetailInput("User name", "alice", Secret: false));
        Assert.False(await _notes.SaveFoundAsync(Orb, first[..1]));
        Assert.Equal("User name=alice (Person)", await DetailsAsync());
        // What's remembered about them isn't their value.
        Assert.DoesNotContain("p4Wz81Tn", _rig.Protector.TryUnprotect((await StoredAsync(_rig.OrbId))!));
    }

    [Fact]
    public async Task What_somebody_saved_themselves_stays_beside_what_the_app_prints_and_a_variables_value_isnt_saved_again()
    {
        await _notes.SaveDetailAsync("gb-orb", null, new DetailInput("Password", "mine"));
        await _rig.AddAsync(new EnvVar { AppId = _rig.OrbId, Key = "ADMIN_PASSWORD", ProtectedValue = _rig.Protector.Protect("fromEnv1") });
        Assert.True(await _notes.SaveFoundAsync(Orb, [new("Password", "x7Kq29Lm"), new("Root password", "fromEnv1")]));
        Assert.Equal("Password=mine (Person) | Password=x7Kq29Lm (Output)", await DetailsAsync());
    }

    [Fact]
    public async Task A_compose_services_output_says_which_service_and_a_preview_or_an_unknown_containers_isnt_saved()
    {
        await using (var db = _rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == _rig.OrbId).ExecuteUpdateAsync(s => s.SetProperty(a => a.WebService, "web"));
        Assert.True(await _notes.SaveFoundAsync(new LogSource("app:orb/web", "orb", "gb-orb"), [new("Password", "x7Kq29Lm")]));
        Assert.True(await _notes.SaveFoundAsync(new LogSource("app:orb/minio", "orb", "gb-orb-minio"), [new("Password", "p4Wz81Tn")]));
        Assert.Equal("Password=x7Kq29Lm (Output) | Password=p4Wz81Tn (Output in minio)", await DetailsAsync());

        await _rig.AddAsync(new AppDefinition { Name = "orb-pr-7", Slug = "orb-pr-7", ParentAppId = _rig.OrbId, Owner = "acme", Repo = "orb" });
        Assert.False(await _notes.SaveFoundAsync(new LogSource("app:orb-pr-7", "orb-pr-7", "gb-orb-pr-7"), [new("Password", "q8Rt52Vx")]));
        Assert.False(await _notes.SaveFoundAsync(new LogSource("ctr:stray", "stray", "stray"), [new("Password", "q8Rt52Vx")]));
    }

    [Fact]
    public async Task A_container_gitberth_keeps_nothing_about_gets_its_record_with_its_first_note()
    {
        Assert.Null(await _rig.RowAsync(a => a.Container == "postgres"));
        Assert.Same(AppNotes.None, await _notes.ReadAsync(null));
        Assert.True((await _notes.SaveTextAsync("postgres", "The shop's database.")).Ok);
        var row = (await _rig.RowAsync(a => a.Container == "postgres"))!;
        Assert.Equal("The shop's database.", (await _notes.ReadAsync(row.Id))!.Text);
        Assert.False((await _notes.SaveTextAsync("no-such-container", "x")).Ok);
        // Its container's output is found by its name.
        Assert.True(await _notes.SaveFoundAsync(new LogSource("ctr:postgres", "postgres", "postgres"), [new("Password", "x7Kq29Lm")]));
        // What's in the container's own variables is there already.
        var own = (await _rig.Catalog.SnapshotAsync(row.Id))!.Settings.Env.First(e => e.Value.Length > 0);
        Assert.False(await _notes.SaveFoundAsync(new LogSource("ctr:postgres", "postgres", "postgres"), [new("Password", own.Value)]));
    }

    [Fact]
    public async Task Only_those_who_may_see_secrets_read_them_and_only_those_who_may_change_apps_write_them()
    {
        await _notes.SaveDetailAsync("gb-orb", null, new DetailInput("Password", "one"));
        using (Rights.Begin(new Who(2, "vera", UserRole.Viewer)))
        {
            await Assert.ThrowsAsync<RightsException>(() => _notes.ReadAsync(_rig.OrbId));
            await Assert.ThrowsAsync<RightsException>(() => _notes.SaveTextAsync("gb-orb", "x"));
            await Assert.ThrowsAsync<RightsException>(() => _notes.SaveDetailAsync("gb-orb", null, new DetailInput("a", "b")));
            await Assert.ThrowsAsync<RightsException>(() => _notes.RemoveDetailAsync("gb-orb", "x"));
            await Assert.ThrowsAsync<RightsException>(() => _notes.SaveAsync("gb-orb", [], "x", false));
            await Assert.ThrowsAsync<RightsException>(() => _notes.StartOverAsync(_rig.OrbId));
        }
        using (Rights.Begin(new Who(3, "dev", UserRole.Developer)))
        {
            Assert.Single((await _notes.ReadAsync(_rig.OrbId))!.Details);
            Assert.True((await _notes.SaveTextAsync("gb-orb", "x")).Ok);
        }
    }

    [Fact]
    public async Task A_preview_has_no_notes_of_its_own()
    {
        await _rig.AddAsync(new AppDefinition { Name = "orb-pr-7", Slug = "orb-pr-7", ParentAppId = _rig.OrbId, Owner = "acme", Repo = "orb" });
        Assert.Equal((false, "orb-pr-7 is a preview, which has no notes of its own: write them on its app's Notes tab."), Outcome(await _notes.SaveTextAsync("gb-orb-pr-7", "x")));
    }

    [Fact]
    public async Task Notes_encrypted_with_a_key_thats_gone_are_never_written_over_until_somebody_starts_new_ones()
    {
        await _notes.SaveDetailAsync("gb-orb", null, new DetailInput("Password", "one"));
        var stored = await StoredAsync(_rig.OrbId);
        var other = Service(new SecretProtector(new EphemeralDataProtectionProvider()));

        Assert.Null(await other.ReadAsync(_rig.OrbId));
        var refused = await other.SaveTextAsync("gb-orb", "x");
        Assert.Equal((false, NotesService.Unreadable("orb")), Outcome(refused));
        Assert.False(await other.SaveFoundAsync(Orb, [new("Password", "x7Kq29Lm")]));
        Assert.Equal(stored, await StoredAsync(_rig.OrbId));

        // Those that can be read aren't let go of by mistake.
        Assert.Equal((false, "orb's notes can be read: nothing was deleted."), Outcome(await _notes.StartOverAsync(_rig.OrbId)));
        Assert.Equal((true, "The notes are empty now."), Outcome(await other.StartOverAsync(_rig.OrbId)));
        Assert.Null(await StoredAsync(_rig.OrbId));
        Assert.Equal("app.notes.removed", _audit.Entries[^1].Action);
        Assert.True((await other.SaveTextAsync("gb-orb", "New ones.")).Ok);
        Assert.False((await _notes.StartOverAsync(999)).Ok);
    }

    [Fact]
    public async Task Many_changes_at_once_all_count()
    {
        await Task.WhenAll(Enumerable.Range(1, 20).Select(i => _notes.SaveDetailAsync("gb-orb", null, new DetailInput($"Key {i}", $"v{i}"))));
        Assert.Equal(20, (await _notes.ReadAsync(_rig.OrbId))!.Details.Count);
    }

    [Fact]
    public void What_isnt_notes_isnt_read_as_them()
    {
        Assert.Null(AppNotes.Read("not json"));
        Assert.Null(AppNotes.Read("null"));
        var empty = AppNotes.Read("{}")!;
        Assert.True(empty.Empty);
        Assert.Empty(empty.Dismissed);
    }
}
