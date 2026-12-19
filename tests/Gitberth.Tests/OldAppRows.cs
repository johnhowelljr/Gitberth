using Microsoft.Data.Sqlite;

namespace Gitberth.Tests;

/// <summary>
/// An app as an older Gitberth saved it, for the migrations' tests: written with SQL into the Apps table as it was then
/// (today's model may have columns that table doesn't have yet). Every column without a default gets a value of its own:
/// its enums by name and its times as EF Core writes them.
/// </summary>
internal static class OldAppRows
{
    /// <summary>Adds an app named and slugged <paramref name="name"/>; its ID.</summary>
    public static int Insert(SqliteConnection connection, string name)
    {
        var columns = new List<(string Name, string Type)>();
        using (var info = connection.CreateCommand())
        {
            info.CommandText = """SELECT "name", "type", "notnull", "dflt_value" FROM pragma_table_info('Apps')""";
            using var reader = info.ExecuteReader();
            while (reader.Read())
                if (reader.GetInt32(2) == 1 && reader.IsDBNull(3) && reader.GetString(0) != "Id") columns.Add((reader.GetString(0), reader.GetString(1)));
        }
        using var insert = connection.CreateCommand();
        insert.CommandText = $"""INSERT INTO "Apps" ({string.Join(", ", columns.Select(c => $"\"{c.Name}\""))}) VALUES ({string.Join(", ", columns.Select((_, i) => $"$p{i}"))}); SELECT last_insert_rowid();""";
        for (var i = 0; i < columns.Count; i++) insert.Parameters.AddWithValue($"$p{i}", Value(name, columns[i].Name, columns[i].Type));
        return Convert.ToInt32(insert.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The names of the Apps table's columns as it is now.</summary>
    public static HashSet<string> Columns(SqliteConnection connection)
    {
        using var info = connection.CreateCommand();
        info.CommandText = """SELECT "name" FROM pragma_table_info('Apps')""";
        using var reader = info.ExecuteReader();
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    private static object Value(string name, string column, string type) => column switch
    {
        "Name" or "Slug" or "Repo" => name,
        "Owner" => "acme",
        "Branch" => "main",
        "RestartPolicy" => "unless-stopped",
        "DesiredState" => "Running",
        "DockerfileMode" => "Auto",
        "Source" => "Git",
        "CreatedAt" or "UpdatedAt" => "2026-12-14 13:00:00",
        _ => type.ToUpperInvariant() switch { "INTEGER" => 0, "REAL" => 0.0, _ => "" },
    };
}
