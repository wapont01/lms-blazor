using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Data;

namespace Lms.Application.Services;

public sealed class NewHampshireOplcBulkImportService(ApplicationDbContext db)
{
    public const string State = "New Hampshire";
    public const string SourcePage = "https://www.oplc.nh.gov/list-oplc-licensees-and-their-license-types";
    public const string FileName = "real-estate-verification.xlsx";

    public static string ParserVersion => NewHampshireOplcCaptureSeed.BulkParserVersion;
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
    [
        new(FileName, FileName, 7) { SourceUrl = SourcePage }
    ];

    public static long CheckFile(string path) => NewHampshireOplcCaptureSeed.CheckFile(path);

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(string root,
        CancellationToken cancellationToken = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(
            manifest, cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("Missing New Hampshire roster manifest.");
        if (entries.Count != Definitions.Count)
        {
            throw new InvalidDataException("The New Hampshire import must contain exactly one official roster workbook.");
        }

        var definition = Definitions[0];
        var entry = entries[0];
        if (entry.File.Replace('/', '\\') != definition.RelativePath
            || entry.SourceUrl != definition.Url
            || entry.Rows <= 0
            || entry.Bytes <= 0
            || entry.VerifiedAtUtc == default
            || entry.Columns is null
            || entry.Columns.Count != 1
            || !entry.Columns.TryGetValue(definition.Columns.ToString(CultureInfo.InvariantCulture), out var declaredRows)
            || declaredRows != entry.Rows)
        {
            throw new InvalidDataException("Invalid manifest metadata for the New Hampshire roster workbook.");
        }

        var path = FloridaBulkImportService.ArchiveFile(root, entry.File);
        await using (var file = File.OpenRead(path))
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken));
            if (file.Length != entry.Bytes || !hash.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("New Hampshire roster workbook hash or size mismatch.");
            }
        }

        var rows = CheckFile(path);
        cancellationToken.ThrowIfCancellationRequested();
        if (rows != entry.Rows)
        {
            throw new InvalidDataException("New Hampshire roster row count does not match the collection manifest.");
        }

        progress?.Invoke(definition.Name, rows, entry.Bytes);
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken cancellationToken = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, cancellationToken, progress);
        var file = FloridaBulkImportService.ArchiveFile(root, entries[0].File);
        return await NewHampshireOplcCaptureSeed.ImportBulkWorkbookAsync(
            db, file, entries[0].VerifiedAtUtc.UtcDateTime, cancellationToken, staged);
    }
}
