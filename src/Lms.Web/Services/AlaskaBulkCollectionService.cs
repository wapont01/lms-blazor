using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Services;

namespace Lms.Web.Services;

public sealed class AlaskaBulkCollectionService(
    IServiceScopeFactory scopes, IHttpClientFactory clients, IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment, IConfiguration configuration, ILogger<AlaskaBulkCollectionService> logger)
    : BulkCollectionService(scopes, clients, lifetime, environment,
        new FloridaBulkCollectionOptions { WeeklyEnabled = false, ArchiveDirectory = configuration["AlaskaBulk:ArchiveDirectory"] },
        logger, new AlaskaCbplBulkRosterProvider())
{
    public const long MaxUploadBytes = 100L * 1024 * 1024;
    private readonly string contentRoot = environment.ContentRootPath;

    public async Task ImportFileAsync(Stream source, DateTimeOffset acquiredAt, CancellationToken ct = default)
    {
        if (acquiredAt == default || acquiredAt > DateTimeOffset.UtcNow)
            throw new InvalidDataException("A valid past acquisition time is required.");
        var archiveRoot = configuration["AlaskaBulk:ArchiveDirectory"] is { Length: > 0 } configured
            ? Path.GetFullPath(Path.Combine(contentRoot, configured))
            : Path.Combine(contentRoot, "App_Data", "alaska-bulk");
        var root = Path.Combine(archiveRoot, "uploads", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, AlaskaCbplBulkImportService.FileName);
        try
        {
            await using (var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > MaxUploadBytes) throw new InvalidDataException("Alaska CSV exceeds the 100 MiB limit.");
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            var rows = AlaskaCbplBulkImportService.CheckFile(path, ct);
            await using (var file = File.OpenRead(path))
            {
                var entry = new FloridaBulkManifestEntry(AlaskaCbplBulkImportService.FileName, rows, file.Length,
                    Convert.ToHexString(await SHA256.HashDataAsync(file, ct)), AlaskaCbplBulkImportService.DownloadUrl,
                    acquiredAt, "Administrator-supplied official full CSV; acquisition time supplied by administrator.",
                    new() { ["14"] = rows })
                {
                    Parsing = "Exact 14-column CSV. Original file retains every profession; only Real Estate and Real Estate Office are normalized, with every published status."
                };
                await File.WriteAllTextAsync(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(new[] { entry }), ct);
            }
            await ImportArchiveAsync(root, ct);
        }
        finally { Directory.Delete(root, true); }
    }
}
