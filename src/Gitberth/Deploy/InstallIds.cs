using Gitberth.Data;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Deploy;

/// <summary>
/// This Gitberth's install ID: a GUID made the first time it's asked for and kept in the Settings table from then on
/// (<see cref="SettingKeys.InstallId"/>). Every container Gitberth makes on a server carries it in its labels, so Gitberth
/// tells its own containers there from another Gitberth's, and from anyone else's, whatever their names.
/// </summary>
public static class InstallIds
{
    /// <summary>The install ID: read, or made and kept when there's none yet (another made at the same moment is read back).</summary>
    public static async Task<string> GetAsync(IDbContextFactory<GitberthDb> dbFactory, CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var row = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == SettingKeys.InstallId, ct);
            if (row is not null && Guid.TryParse(row.Value, out var kept)) return kept.ToString("D");
            var made = Guid.NewGuid().ToString("D");
            if (row is null) db.Settings.Add(new Setting { Key = SettingKeys.InstallId, Value = made });
            // One that isn't a GUID (written by hand) is replaced: nothing on a server can carry it yet.
            else db.Settings.Update(new Setting { Key = SettingKeys.InstallId, Value = made });
            try
            {
                await db.SaveChangesAsync(ct);
                return made;
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                // Another made one at the same moment: that one is read back.
            }
        }
    }
}
