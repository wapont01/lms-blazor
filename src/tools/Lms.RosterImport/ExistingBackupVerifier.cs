using Microsoft.Data.Sqlite;

namespace Lms.RosterImport;

public static class ExistingBackupVerifier
{
    private sealed record SchemaObject(string Type, string Name, string Table, string Sql);
    public sealed record VerifiedVersions(long Live, long Backup);

    public static async Task<VerifiedVersions> VerifyAsync(SqliteConnection live, SqliteConnection backup,
        CancellationToken ct = default)
    {
        var liveVersion = await DataVersionAsync(live, ct);
        var backupVersion = await DataVersionAsync(backup, ct);
        await using (var check = backup.CreateCommand())
        {
            check.CommandText = "PRAGMA quick_check";
            await using var rows = await check.ExecuteReaderAsync(ct);
            if (!await rows.ReadAsync(ct) || rows.GetString(0) != "ok" || await rows.ReadAsync(ct))
                throw new InvalidDataException("Existing backup failed SQLite quick_check.");
        }

        var current = await SchemaAsync(live, ct);
        var saved = await SchemaAsync(backup, ct);
        foreach (var item in saved)
            if (!current.TryGetValue(item.Key, out var value) || value != item.Value)
                throw new InvalidDataException($"Existing backup schema differs: {item.Key}");
        var extra = current.Values.Where(item => !saved.ContainsKey(item.Name)).ToArray();
        var extraTables = extra.Where(item => item.Type == "table").ToArray();
        if (extra.Any(item => item.Type != "table" &&
                              (item.Type != "index" || !extraTables.Any(table => table.Name == item.Table)))
            || extraTables.Any(item => item.Sql.Contains("VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Live database has unsupported schema changes since the backup.");
        foreach (var table in extraTables)
        {
            await using var command = live.CreateCommand();
            command.CommandText = $"SELECT EXISTS(SELECT 1 FROM {Quote(table.Name)})";
            if (Convert.ToInt64(await command.ExecuteScalarAsync(ct)) != 0)
                throw new InvalidDataException($"Live-only table is not empty: {table.Name}");
        }

        var oldMigrations = await MigrationsAsync(backup, ct);
        var newMigrations = await MigrationsAsync(live, ct);
        if (oldMigrations.Count > newMigrations.Count ||
            !oldMigrations.SequenceEqual(newMigrations.Take(oldMigrations.Count)) ||
            (extra.Length > 0 && oldMigrations.Count == newMigrations.Count))
            throw new InvalidDataException("Backup migration history is not a prefix of the live database.");

        foreach (var table in saved.Values.Where(item => item.Type == "table" &&
                     item.Name != "__EFMigrationsHistory" &&
                     !item.Sql.Contains("VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            var order = table.Sql.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase)
                ? await PrimaryKeyOrderAsync(backup, table.Name, ct)
                : "rowid";
            var columns = order == "rowid" ? "rowid, *" : "*";
            var query = $"SELECT {columns} FROM {Quote(table.Name)} ORDER BY {order}";
            await CompareRowsAsync(live, backup, query, table.Name, ct);
            Console.WriteLine($"Backup verified: {table.Name}");
        }
        if (await DataVersionAsync(live, ct) != liveVersion || await DataVersionAsync(backup, ct) != backupVersion)
            throw new InvalidDataException("A database changed during backup verification; retry.");
        return new(liveVersion, backupVersion);
    }

    public static async Task<long> DataVersionAsync(SqliteConnection connection, CancellationToken ct = default,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA data_version";
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
    }

    private static async Task<Dictionary<string, SchemaObject>> SchemaAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, name, tbl_name, sql FROM sqlite_master " +
                              "WHERE type IN ('table','index','trigger') AND name NOT LIKE 'sqlite_%' AND sql IS NOT NULL";
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new Dictionary<string, SchemaObject>(StringComparer.Ordinal);
        while (await reader.ReadAsync(ct))
        {
            var item = new SchemaObject(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
            result.Add(item.Name, item);
        }
        return result;
    }

    private static async Task<List<(string Id, string Version)>> MigrationsAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT MigrationId, ProductVersion FROM __EFMigrationsHistory ORDER BY MigrationId";
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<(string, string)>();
        while (await reader.ReadAsync(ct)) result.Add((reader.GetString(0), reader.GetString(1)));
        return result;
    }

    private static async Task<string> PrimaryKeyOrderAsync(SqliteConnection connection, string table, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({Quote(table)})";
        await using var reader = await command.ExecuteReaderAsync(ct);
        var columns = new SortedDictionary<long, string>();
        while (await reader.ReadAsync(ct))
        {
            var position = reader.GetInt64(5);
            if (position > 0) columns.Add(position, Quote(reader.GetString(1)));
        }
        if (columns.Count == 0) throw new InvalidDataException($"Missing primary key: {table}");
        return string.Join(", ", columns.Values);
    }

    private static async Task CompareRowsAsync(SqliteConnection live, SqliteConnection backup, string sql,
        string table, CancellationToken ct)
    {
        await using var leftCommand = live.CreateCommand();
        await using var rightCommand = backup.CreateCommand();
        leftCommand.CommandText = rightCommand.CommandText = sql;
        await using var left = await leftCommand.ExecuteReaderAsync(ct);
        await using var right = await rightCommand.ExecuteReaderAsync(ct);
        while (await left.ReadAsync(ct))
        {
            if (!await right.ReadAsync(ct) || left.FieldCount != right.FieldCount)
                throw new InvalidDataException($"Existing backup rows differ: {table}");
            for (var index = 0; index < left.FieldCount; index++)
                if (!Equal(left.GetValue(index), right.GetValue(index)))
                    throw new InvalidDataException($"Existing backup contents differ: {table}");
        }
        if (await right.ReadAsync(ct)) throw new InvalidDataException($"Existing backup rows differ: {table}");
    }

    private static bool Equal(object left, object right) =>
        left is byte[] bytes && right is byte[] other ? bytes.AsSpan().SequenceEqual(other)
        : left is double a && right is double b ? BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b)
        : left.Equals(right);

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
}
