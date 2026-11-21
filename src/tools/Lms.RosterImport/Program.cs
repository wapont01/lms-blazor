using System.Text.Json;
using System.Globalization;
using Lms.Application.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

if (args.Length < 3)
{
    Console.Error.WriteLine("Usage: Lms.RosterImport <roster-root> <existing-db> <new-report.json> [--state <name>] [--source-set <name>] [--apply] [--approve-interim] [--backup-directory <path>] [--minimum-free-mib <MiB>]");
    return 2;
}
var apply = false;
var approveInterim = false;
string? stateFilter = null;
string? sourceSet = null;
string? backupDirectoryArgument = null;
long? minimumFreeBytes = null;
var options = args.Skip(3).ToArray();
for (var index = 0; index < options.Length; index++)
{
    switch (options[index])
    {
        case "--apply" when !apply:
            apply = true;
            break;
        case "--approve-interim" when !approveInterim:
            approveInterim = true;
            break;
        case "--state" when stateFilter is null && index + 1 < options.Length:
            stateFilter = options[++index];
            break;
        case "--source-set" when sourceSet is null && index + 1 < options.Length:
            sourceSet = options[++index];
            break;
        case "--backup-directory" when backupDirectoryArgument is null && index + 1 < options.Length:
            backupDirectoryArgument = options[++index];
            break;
        case "--minimum-free-mib" when minimumFreeBytes is null && index + 1 < options.Length:
            if (!long.TryParse(options[++index], NumberStyles.None, CultureInfo.InvariantCulture, out var mib)
                || mib <= 0 || mib > long.MaxValue / (1024 * 1024))
                throw new ArgumentException("--minimum-free-mib must be a positive whole number.");
            minimumFreeBytes = mib * 1024 * 1024;
            break;
        default:
            Console.Error.WriteLine("Usage: Lms.RosterImport <roster-root> <existing-db> <new-report.json> [--state <name>] [--source-set <name>] [--apply] [--approve-interim] [--backup-directory <path>] [--minimum-free-mib <MiB>]");
            return 2;
    }
}
if ((approveInterim && !apply) || (backupDirectoryArgument is not null && !apply) || (minimumFreeBytes is not null && !apply)
    || string.IsNullOrWhiteSpace(stateFilter) && options.Contains("--state")
    || string.IsNullOrWhiteSpace(sourceSet) && options.Contains("--source-set")
    || string.IsNullOrWhiteSpace(backupDirectoryArgument) && options.Contains("--backup-directory"))
{
    Console.Error.WriteLine("Invalid options. --approve-interim, --backup-directory and --minimum-free-mib require --apply; options require values.");
    return 2;
}
var root = Path.GetFullPath(args[0]);
var dbPath = Path.GetFullPath(args[1]);
var reportPath = Path.GetFullPath(args[2]);
if (!File.Exists(dbPath)) throw new FileNotFoundException("Import requires an existing migrated application database.", dbPath);
if (File.Exists(reportPath)) throw new IOException("Use a new report path; existing reports are never overwritten.");
IReadOnlyList<RosterImportSource>? sources = null;
if (sourceSet is not null && !RosterImportSources.Named.TryGetValue(sourceSet, out sources))
    throw new InvalidOperationException($"Unknown roster source set: {sourceSet}");
if (sourceSet is not null && approveInterim)
    throw new InvalidOperationException("Named review source sets cannot be approved by the import command.");
var batches = RosterSourceImport.Prepare(root, sources, stateFilter);
if (sourceSet is "indiana-new-mexico-20261115" or "north-carolina-broker-review")
    batches = batches.Select(batch => batch with
    {
        SourceName = $"{batch.State} INCOMPLETE review capture; see canonical manifest and held records"
    }).ToList();
if (stateFilter is not null)
{
    batches = batches.Where(batch => string.Equals(batch.State, stateFilter, StringComparison.OrdinalIgnoreCase)).ToList();
    if (batches.Count == 0) throw new InvalidOperationException($"No roster import batch exists for state: {stateFilter}");
}
if (backupDirectoryArgument is not null && !Directory.Exists(backupDirectoryArgument))
    throw new DirectoryNotFoundException($"Backup directory does not exist: {backupDirectoryArgument}");
Console.WriteLine(stateFilter is not null ? $"Scope: {stateFilter}"
    : sourceSet is null ? "Scope: all prepared jurisdictions" : "Scope: selected source set");
if (sourceSet is not null) Console.WriteLine($"Source set: {sourceSet}");
foreach (var batch in batches)
{
    Console.WriteLine($"{batch.State}: {batch.Records.Count(record => !record.Business):N0} individuals, {batch.Records.Count(record => record.Business):N0} firms");
    foreach (var file in batch.Evidence)
    {
        foreach (var exclusion in file.Exclusions)
            Console.WriteLine($"  EXCLUDED {exclusion.Value:N0}: {exclusion.Key} ({Path.GetFileName(file.File)})");
        foreach (var warning in file.Warnings)
            Console.WriteLine($"  WARNING {warning.Value:N0}: {warning.Key} ({Path.GetFileName(file.File)})");
    }
}
var json = new JsonSerializerOptions { WriteIndented = true };
if (!apply)
{
    File.WriteAllText(reportPath, JsonSerializer.Serialize(batches.Select(batch => new
    {
        batch.State, batch.SourceUrl, batch.CapturedAt, batch.Fingerprint,
        Individuals = batch.Records.Count(record => !record.Business), Firms = batch.Records.Count(record => record.Business),
        Sources = batch.Evidence
    }), json));
    Console.WriteLine("Preflight complete; database unchanged.");
    return 0;
}
var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString();
await using var connection = new SqliteConnection(connectionString);
await connection.OpenAsync();
var backupDirectory = backupDirectoryArgument is null ? Path.GetDirectoryName(dbPath)! : Path.GetFullPath(backupDirectoryArgument);
var backupPath = Path.Combine(backupDirectory, Path.GetFileName(dbPath) + ".before-roster-import-" +
    DateTime.UtcNow.ToString("yyyyMMddTHHmmss") + "-" + Guid.NewGuid().ToString("N") + ".db");
if (File.Exists(backupPath)) throw new IOException($"Backup path already exists: {backupPath}");
if (minimumFreeBytes is { } reserve)
{
    await using var size = connection.CreateCommand();
    size.CommandText = "SELECT (SELECT page_count FROM pragma_page_count) * (SELECT page_size FROM pragma_page_size)";
    var backupBytes = Convert.ToInt64(await size.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    if (FreeBytes(backupDirectory) < checked(backupBytes + reserve) || FreeBytes(dbPath) < reserve)
        throw new IOException("Insufficient free disk space for the backup and requested reserve.");
}
await using (var backup = new SqliteConnection(new SqliteConnectionStringBuilder
    { DataSource = backupPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
{
    await backup.OpenAsync();
    connection.BackupDatabase(backup);
    await using var check = backup.CreateCommand();
    check.CommandText = "PRAGMA quick_check";
    await using var rows = await check.ExecuteReaderAsync();
    if (!await rows.ReadAsync() || rows.GetString(0) != "ok" || await rows.ReadAsync())
        throw new InvalidDataException($"Pre-import SQLite backup failed its integrity check: {backupPath}");
}
Console.WriteLine($"SQLite backup: {backupPath}");
if (minimumFreeBytes is { } minimum && (FreeBytes(dbPath) < minimum || FreeBytes(backupDirectory) < minimum))
    throw new IOException("Disk space fell below the requested reserve after backup; no import was started.");
await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
var before = await ProtectedCounts();
var results = new List<RosterImportResult>();
using var stopMonitor = new CancellationTokenSource();
using var stopImport = new CancellationTokenSource();
string? diskFailure = null;
var monitor = MonitorFreeSpaceAsync();
try
{
    foreach (var batch in batches)
    {
        stopImport.Token.ThrowIfCancellationRequested();
        var result = await RosterSourceImport.ApplyAsync(db, batch, approveInterim, stopImport.Token);
        results.Add(result);
        File.WriteAllText(reportPath, JsonSerializer.Serialize(new { Backup = backupPath, Complete = false, Results = results }, json));
        Console.WriteLine($"{batch.State}: {(result.Imported ? "imported" : "already present")} ({result.Status})");
        var repeat = await RosterSourceImport.ApplyAsync(db, batch, ct: stopImport.Token);
        if (repeat.Imported || repeat.SnapshotId != result.SnapshotId)
            throw new InvalidDataException("Import idempotence verification failed.");
    }
}
catch (OperationCanceledException ex) when (diskFailure is not null)
{
    throw new IOException(diskFailure, ex);
}
finally
{
    stopMonitor.Cancel();
    await monitor;
}
if (diskFailure is not null) throw new IOException(diskFailure);
var after = await ProtectedCounts();
if (before != after) throw new InvalidDataException("User, enrollment, certificate or license-link counts changed during roster import.");
File.WriteAllText(reportPath, JsonSerializer.Serialize(new { Backup = backupPath, Complete = true, UnrelatedCountsUnchanged = true, IdempotentRepeat = true, Results = results }, json));
Console.WriteLine("Import complete; repeat safety and unchanged unrelated table counts verified.");
return 0;

async Task<string> ProtectedCounts() => string.Join("|", await db.UserAccounts.CountAsync(),
    await db.Enrollments.CountAsync(), await db.CompletionCertificates.CountAsync(), await db.UserRegulatoryLicenseLinks.CountAsync(),
    await db.RosterAccountRequests.CountAsync());

static long FreeBytes(string path) => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;

async Task MonitorFreeSpaceAsync()
{
    if (minimumFreeBytes is not { } minimum) return;
    while (!stopMonitor.IsCancellationRequested)
    {
        try
        {
            if (FreeBytes(dbPath) < minimum || FreeBytes(backupDirectory) < minimum)
                diskFailure = "Disk space fell below the requested reserve; the current import was cancelled.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diskFailure = $"Disk space could not be checked; the current import was cancelled: {ex.Message}";
        }
        if (diskFailure is not null)
        {
            stopImport.Cancel();
            return;
        }
        try { await Task.Delay(TimeSpan.FromSeconds(1), stopMonitor.Token); }
        catch (OperationCanceledException) when (stopMonitor.IsCancellationRequested) { return; }
    }
}
