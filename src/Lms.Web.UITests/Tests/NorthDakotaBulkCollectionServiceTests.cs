using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Lms.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class NorthDakotaBulkCollectionServiceTests
{
    [Fact]
    public async Task TenPercentDropPreservesCurrentArchivePersistsReviewAndRequiresExplicitApproval()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        await using var collection = fixture.NewNorthDakotaCollection();
        var path = Path.Combine(fixture.Root, NorthDakotaNdrecBulkImportService.FileName);
        var rows = Enumerable.Range(0, 20).Select(i => new NorthDakotaNdrecRecord(i, $"Example, Licensee {i}",
            "Salesperson", (100 + i).ToString(), "", "", "Fargo", "ND", "Active", "01/01/2020",
            "12/31/2026", "1 Main St", new string('A', 64))).ToArray();
        async Task UploadAsync(int count)
        {
            var capture = new NorthDakotaNdrecCapture(NorthDakotaNdrecBulkImportService.SourcePage, DateTimeOffset.UtcNow,
                "%%", "", 20, 1, count, rows.Take(count).ToList());
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(capture));
            await collection.ImportFilesAsync([new(NorthDakotaNdrecBulkImportService.FileName,
                NorthDakotaNdrecBulkImportService.FileName, new FileInfo(path).Length, () => File.OpenRead(path))],
                DateTimeOffset.UtcNow);
        }
        await UploadAsync(20);
        var previous = await collection.GetStatusAsync();
        var archive = await collection.GetExportPathAsync(NorthDakotaNdrecBulkImportService.FileName);

        await UploadAsync(18);

        var held = await collection.GetStatusAsync();
        Assert.Equal("NeedsReview", held.State);
        Assert.Equal("Validated; awaiting review", Assert.Single(held.Files).State);
        Assert.Equal(previous.SnapshotId, held.SnapshotId);
        Assert.Equal(previous.CompletedAtUtc, held.CompletedAtUtc);
        Assert.NotNull(held.ReviewSnapshotId);
        Assert.Contains("10.0%", held.ReviewMessage);
        Assert.Equal(archive, await collection.GetExportPathAsync(NorthDakotaNdrecBulkImportService.FileName));
        var statusPath = Path.Combine(fixture.Root, "ndrec-stored", "status.json");
        var saved = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(statusPath))!;
        saved["Status"]!["Files"]![0]!["State"] = "Validating";
        await File.WriteAllTextAsync(statusPath, saved.ToJsonString());
        await using var restarted = fixture.NewNorthDakotaCollection();
        var recovered = await restarted.GetStatusAsync();
        Assert.Equal(held.ReviewSnapshotId, recovered.ReviewSnapshotId);
        Assert.Equal("Validated; awaiting review", Assert.Single(recovered.Files).State);
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(previous.SnapshotId, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).FirstAsync()).Id);
        var pending = await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == held.ReviewSnapshotId);
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, pending.Status);
        Assert.Null(pending.ActivatedAtUtc);
        var service = new RegulatoryDirectoryService(db, new AuditLogService(db));

        Assert.True(await service.ApproveAsync(pending.Id, Guid.NewGuid(), "admin@example.test"));

        var approved = await restarted.GetStatusAsync();
        Assert.Equal("Completed", approved.State);
        Assert.Equal("Validated and approved", Assert.Single(approved.Files).State);
        Assert.Null(approved.ReviewSnapshotId);
        Assert.Equal(pending.Id, approved.SnapshotId);
        Assert.NotEqual(archive, await restarted.GetExportPathAsync(NorthDakotaNdrecBulkImportService.FileName));
    }

    [Fact]
    public async Task ManualCapturePublishesAndRetainsCurrentSnapshotAndArchiveOnInvalidUpload()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        await using var collection = fixture.NewNorthDakotaCollection();
        var path = Path.Combine(fixture.Root, NorthDakotaNdrecBulkImportService.FileName);
        var record = new NorthDakotaNdrecRecord(0, "Example, Licensee", "Broker", "123", "Example Realty",
            "456", "Fargo", "ND", "Active", "01/01/2020", "12/31/2026", "1 Main St", new string('A', 64));
        var capture = new NorthDakotaNdrecCapture(NorthDakotaNdrecBulkImportService.SourcePage, DateTimeOffset.UtcNow,
            "%%", "", 20, 1, 1, [record]);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(capture));
        BulkRosterUpload Upload() => new(NorthDakotaNdrecBulkImportService.FileName,
            NorthDakotaNdrecBulkImportService.FileName, new FileInfo(path).Length, () => File.OpenRead(path));
        Assert.True(collection.SupportsDownload);

        await collection.ImportFilesAsync([Upload()], DateTimeOffset.UtcNow);

        var status = await collection.GetStatusAsync();
        Assert.Equal("Completed", status.State);
        Assert.NotNull(status.SnapshotId);
        Assert.Null(status.NextRunAtUtc);
        Assert.Equal("Manually uploaded and validated", Assert.Single(status.Files).State);
        var export = await collection.GetExportPathAsync(NorthDakotaNdrecBulkImportService.FileName);
        Assert.Equal(await File.ReadAllBytesAsync(path), await File.ReadAllBytesAsync(export!));
        Assert.NotNull(await collection.GetExportPathAsync("manifest.json"));
        Assert.Equal(0, fixture.Handler.Calls);
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var snapshot = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).SingleAsync();
        Assert.Equal(status.SnapshotId, snapshot.Id);
        Assert.Equal("North Dakota", snapshot.State);
        Assert.Equal(1, await db.RegulatorySourceRecords.CountAsync());

        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(capture with { SearchAddressState = "ND" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => collection.ImportFilesAsync([Upload()], DateTimeOffset.UtcNow));
        var failed = await collection.GetStatusAsync();
        Assert.Equal("Failed", failed.State);
        Assert.Equal(status.SnapshotId, failed.SnapshotId);
        Assert.Equal(export, await collection.GetExportPathAsync(NorthDakotaNdrecBulkImportService.FileName));
        Assert.Equal(1, await db.RegulatoryDataSnapshots.CountAsync());
    }
}
