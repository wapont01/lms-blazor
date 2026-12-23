using System.IO.Compression;
using Microsoft.Data.Sqlite;

namespace Lms.Web.Services;

internal sealed class CollectorCheckpointIndex : IDisposable
{
    private const int BatchSize = 256;
    private const int MaximumPayloadBytes = 16 * 1024 * 1024;
    private const int MaximumIndexBytes = 256 * 1024 * 1024;
    private readonly string root;
    private readonly Action<string> report;
    private readonly SemaphoreSlim gate = new(1, 1);
    private SqliteConnection? connection;
    private SqliteCommand? select;
    private SqliteTransaction? batch;
    private int pending;

    public long CacheHits { get; private set; }

    public CollectorCheckpointIndex(string root, Action<string> report)
    {
        this.root = root;
        this.report = report;
        try
        {
            connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "checkpoint-index-v1.sqlite"),
                Pooling = false,
                DefaultTimeout = 1
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                CREATE TABLE IF NOT EXISTS checkpoints (
                    path TEXT PRIMARY KEY, modified INTEGER NOT NULL,
                    created INTEGER NOT NULL, length INTEGER NOT NULL, payload BLOB NOT NULL
                );
                """;
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA page_size;";
            var pageSize = (long)command.ExecuteScalar()!;
            command.CommandText = $"PRAGMA max_page_count = {MaximumIndexBytes / pageSize};";
            command.ExecuteScalar();
            select = connection.CreateCommand();
            select.CommandText = """
                SELECT payload FROM checkpoints
                WHERE path = $path AND modified = $modified AND created = $created AND length = $length
                """;
            select.Parameters.Add("$path", SqliteType.Text);
            select.Parameters.Add("$modified", SqliteType.Integer);
            select.Parameters.Add("$created", SqliteType.Integer);
            select.Parameters.Add("$length", SqliteType.Integer);
            select.Prepare();
        }
        catch (SqliteException error)
        {
            Disable(error);
        }
    }

    public async Task<byte[]> ReadAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > MaximumPayloadBytes)
            return await File.ReadAllBytesAsync(path, ct);
        var key = Path.GetRelativePath(root, path);
        var modified = file.LastWriteTimeUtc.Ticks;
        var created = file.CreationTimeUtc.Ticks;
        var length = file.Length;
        await gate.WaitAsync(ct);
        try
        {
            if (select is not null)
            {
                select.Transaction = batch;
                select.Parameters[0].Value = key;
                select.Parameters[1].Value = modified;
                select.Parameters[2].Value = created;
                select.Parameters[3].Value = length;
                if (select.ExecuteScalar() is byte[] cached)
                {
                    if (cached.LongLength == length)
                    {
                        CacheHits++;
                        return cached;
                    }
                    var decoded = new byte[checked((int)length)];
                    if (BrotliDecoder.TryDecompress(cached, decoded, out var written) && written == decoded.Length)
                    {
                        CacheHits++;
                        return decoded;
                    }
                    report("Checkpoint index payload could not be decoded; rereading the original checkpoint file.");
                }
            }
        }
        catch (SqliteException error)
        {
            Disable(error);
        }
        finally { gate.Release(); }

        var bytes = await File.ReadAllBytesAsync(path, ct);
        file.Refresh();
        if (!file.Exists || file.Length != length || bytes.LongLength != length
            || file.LastWriteTimeUtc.Ticks != modified || file.CreationTimeUtc.Ticks != created)
            return bytes;

        await gate.WaitAsync(ct);
        try
        {
            if (connection is not null)
            {
                batch ??= connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = batch;
                command.CommandText = """
                    INSERT INTO checkpoints(path, modified, created, length, payload)
                    VALUES ($path, $modified, $created, $length, $payload)
                    ON CONFLICT(path) DO UPDATE SET modified = excluded.modified, created = excluded.created,
                        length = excluded.length, payload = excluded.payload
                    """;
                AddIdentity(command);
                var compressed = new byte[bytes.Length];
                var payload = BrotliEncoder.TryCompress(bytes, compressed, out var written, quality: 1, window: 18)
                    && written < bytes.Length ? compressed[..written] : bytes;
                command.Parameters.AddWithValue("$payload", payload);
                command.ExecuteNonQuery();
                if (++pending == BatchSize)
                    Commit();
            }
        }
        catch (SqliteException error)
        {
            Disable(error);
        }
        finally { gate.Release(); }
        return bytes;

        void AddIdentity(SqliteCommand command)
        {
            command.Parameters.AddWithValue("$path", key);
            command.Parameters.AddWithValue("$modified", modified);
            command.Parameters.AddWithValue("$created", created);
            command.Parameters.AddWithValue("$length", length);
        }
    }

    private void Commit()
    {
        batch?.Commit();
        batch?.Dispose();
        batch = null;
        pending = 0;
    }

    private void Disable(SqliteException error)
    {
        select?.Dispose();
        select = null;
        connection?.Dispose();
        connection = null;
        batch = null;
        report($"Checkpoint index unavailable; reading original checkpoint files: {error.Message}");
    }

    public void Dispose()
    {
        try { Commit(); }
        catch (SqliteException error) { Disable(error); }
        finally
        {
            select?.Dispose();
            connection?.Dispose();
            gate.Dispose();
        }
    }
}
