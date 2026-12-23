using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class NewMexicoRldCaptureTests
{
    [Fact]
    public async Task BulkManifestAcceptsCaseInsensitiveSha256()
    {
        var path = CreateCapture();
        var root = Path.Combine(Path.GetTempPath(), "new-mexico-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var capture = await NewMexicoRldCapture.ValidateAsync(path);
            var target = Path.Combine(root, NewMexicoRldCapture.CaptureFileName);
            File.Copy(path, target);
            await File.WriteAllTextAsync(Path.Combine(root, "manifest.json"),
                JsonSerializer.Serialize(new[]
                {
                    new FloridaBulkManifestEntry(NewMexicoRldCapture.CaptureFileName,
                        capture.Rows.Count, new FileInfo(target).Length, capture.Hash.ToLowerInvariant(),
                        NewMexicoRldCapture.SourcePage, DateTimeOffset.UtcNow, "test",
                        new() { ["1"] = capture.Rows.Count })
                }));

            var entries = await NewMexicoRldCapture.ValidateBulkArchiveAsync(root);

            Assert.Single(entries);
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RepeatedAllStatusCaptureHoldsAmbiguousRowsAndImportsOnlyForReview()
    {
        var path = CreateCapture();
        var repeatPath = CreateCapture();
        try
        {
            var archive = await NewMexicoRldCapture.ValidateAsync(path);
            var repeatedArchive = await NewMexicoRldCapture.ValidateAsync(repeatPath);
            Assert.Equal(archive.SnapshotFingerprint, repeatedArchive.SnapshotFingerprint);
            Assert.Equal(6, archive.Rows.Count);
            Assert.Equal(3, archive.Rows.Count(row => row.HoldReason is not null));
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var service = new NewMexicoRldCapture(db);
            var id = await service.ImportAsync(path);
            Assert.Equal(id, await service.ImportAsync(repeatPath));
            Assert.Equal(RegulatorySnapshotStatuses.PendingReview, (await db.RegulatoryDataSnapshots.SingleAsync()).Status);
            Assert.Equal(6, await db.RegulatorySourceRecords.CountAsync());
            Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
            Assert.Equal(1, await db.RegulatoryFirms.CountAsync());
            Assert.Empty(await db.RegulatoryFirmLicenseeAffiliations.ToListAsync());
            Assert.All(await db.RegulatoryLicensees.ToListAsync(), person => Assert.Null(person.OriginalLicenseDate));
        }
        finally { File.Delete(path); File.Delete(repeatPath); }
    }

    [Fact]
    public async Task ChangedRepeatIsRejectedBeforeImport()
    {
        var path = CreateCapture(drift: true);
        try
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => NewMexicoRldCapture.ValidateAsync(path));
            Assert.Contains("repeated query differs", error.Message);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("source")]
    [InlineData("licensee")]
    [InlineData("firm")]
    public async Task ReimportRejectsCorruptExistingRecordsEvenWhenCountsMatch(string kind)
    {
        var path = CreateCapture();
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var service = new NewMexicoRldCapture(db);
            var id = await service.ImportAsync(path);
            if (kind == "source")
                (await db.RegulatorySourceRecords.FirstAsync()).LicenseStatus = "Corrupt";
            else if (kind == "licensee")
                (await db.RegulatoryLicensees.FirstAsync()).Name = "Corrupt";
            else
                (await db.RegulatoryFirms.FirstAsync()).LegalName = "Corrupt";
            await db.SaveChangesAsync();

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.ImportAsync(path));
            Assert.Contains("differ from their evidence", error.Message);
            Assert.Equal(1, await db.RegulatoryDataSnapshots.CountAsync());
            Assert.Equal(RegulatorySnapshotStatuses.PendingReview,
                (await db.RegulatoryDataSnapshots.SingleAsync(snapshot => snapshot.Id == id)).Status);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ChangedCaptureStoresOnlyDeltasAndKeepsHistoricalMembership()
    {
        var firstPath = CreateCapture();
        var secondPath = CreateCapture(variant: "updated");
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var service = new NewMexicoRldCapture(db);
            var firstId = await service.ImportAsync(firstPath);
            var firstQualifyingBroker = await db.RegulatoryLicensees.SingleAsync(person =>
                person.SnapshotId == firstId && person.LicenseType == "Qualifying Broker");
            var firstSourceCount = await db.RegulatorySourceRecords.CountAsync();

            var secondId = await service.ImportAsync(secondPath);
            Assert.NotEqual(firstId, secondId);
            Assert.Equal(8, await db.RegulatorySourceRecords.CountAsync());
            Assert.Equal(4, await db.RegulatoryLicensees.CountAsync());
            Assert.Equal(1, await db.RegulatoryFirms.CountAsync());
            Assert.Equal("Active", (await db.RegulatoryLicensees.SingleAsync(person =>
                person.Id == firstQualifyingBroker.Id)).LicenseStatus);

            Assert.Equal(2, await db.NewMexicoRosterSnapshots.CountAsync());
            Assert.Equal(6, await db.NewMexicoRosterSources.CountAsync(member => member.SnapshotId == firstId));
            Assert.Equal(7, await db.NewMexicoRosterSources.CountAsync(member => member.SnapshotId == secondId));
            Assert.Equal(2, await db.NewMexicoRosterLicensees.CountAsync(member => member.SnapshotId == firstId));
            Assert.Equal(3, await db.NewMexicoRosterLicensees.CountAsync(member => member.SnapshotId == secondId));
            Assert.Single(await db.NewMexicoRosterFirms.Where(member => member.SnapshotId == secondId).ToListAsync());
            Assert.Equal(firstSourceCount + 2, await db.RegulatorySourceRecords.CountAsync());

            var sharedInstructor = await db.RegulatoryLicensees.SingleAsync(person =>
                person.SnapshotId == firstId && person.LicenseType == "Continuing Education Instructor");
            db.RegulatoryLicensees.Remove(sharedInstructor);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();
            Assert.True(await db.RegulatoryLicensees.AnyAsync(person => person.Id == sharedInstructor.Id));

            var repeatedId = await service.ImportAsync(secondPath);
            Assert.Equal(secondId, repeatedId);
            Assert.Equal(8, await db.RegulatorySourceRecords.CountAsync());
            Assert.Equal(6, await db.NewMexicoRosterSources.CountAsync(member => member.SnapshotId == firstId));
        }
        finally { File.Delete(firstPath); File.Delete(secondPath); }
    }

    [Fact]
    public async Task MissingRowsAreAbsentFromTheNewSnapshotWithoutDeletingHistory()
    {
        var firstPath = CreateCapture();
        var secondPath = CreateCapture(variant: "missing");
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var service = new NewMexicoRldCapture(db);
            var firstId = await service.ImportAsync(firstPath);
            var firstQualifying = await db.RegulatoryLicensees.SingleAsync(person =>
                person.SnapshotId == firstId && person.LicenseType == "Qualifying Broker");
            var secondId = await service.ImportAsync(secondPath);

            Assert.Equal(6, await db.NewMexicoRosterSources.CountAsync(member => member.SnapshotId == secondId));
            Assert.Equal(0, await db.NewMexicoRosterLicensees.CountAsync(member =>
                member.SnapshotId == secondId && member.LicenseeId == firstQualifying.Id));
            Assert.Equal(2, await db.NewMexicoRosterLicensees.CountAsync(member => member.SnapshotId == secondId));
            Assert.True(await db.RegulatoryLicensees.AnyAsync(person => person.Id == firstQualifying.Id));
            Assert.Equal(7, await db.RegulatorySourceRecords.CountAsync());
        }
        finally { File.Delete(firstPath); File.Delete(secondPath); }
    }

    [Fact]
    public async Task AmbiguousBaselineIdentityIsHeldInsteadOfSelectingAnExistingLicensee()
    {
        var firstPath = CreateCapture();
        var secondPath = CreateCapture(variant: "updated");
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var service = new NewMexicoRldCapture(db);
            var firstId = await service.ImportAsync(firstPath);
            var original = await db.RegulatoryLicensees.SingleAsync(person =>
                person.SnapshotId == firstId && person.LicenseType == "Qualifying Broker");
            var duplicate = new RegulatoryLicensee
            {
                SnapshotId = firstId, State = original.State, LicenseNumber = original.LicenseNumber,
                Name = original.Name, LicenseType = original.LicenseType,
                SourceLicenseType = original.SourceLicenseType, LicenseStatus = original.LicenseStatus,
                LicenseRenewalDate = original.LicenseRenewalDate
            };
            db.RegulatoryLicensees.Add(duplicate);
            db.NewMexicoRosterLicensees.Add(new() { SnapshotId = firstId, LicenseeId = duplicate.Id });
            await db.SaveChangesAsync();

            var secondId = await service.ImportAsync(secondPath);
            Assert.DoesNotContain(await db.NewMexicoRosterLicensees
                .Where(member => member.SnapshotId == secondId)
                .Select(member => member.LicenseeId).ToListAsync(), id => id == original.Id || id == duplicate.Id);
            var source = await (from membership in db.NewMexicoRosterSources
                join record in db.RegulatorySourceRecords on membership.SourceRecordId equals record.Id
                where membership.SnapshotId == secondId && record.LicenseType == "Qualifying Broker"
                select record).SingleAsync();
            using var json = JsonDocument.Parse(source.SourceRecordJson);
            Assert.Contains("Multiple prior licensees", json.RootElement.GetProperty("holdReason").GetString());
        }
        finally { File.Delete(firstPath); File.Delete(secondPath); }
    }

    [Fact]
    public async Task LegacyFullSnapshotWithoutMembershipsIsUsedAsBaseline()
    {
        var firstPath = CreateCapture();
        var secondPath = CreateCapture(variant: "updated");
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var archive = await NewMexicoRldCapture.ValidateAsync(firstPath);
            var legacyId = Guid.NewGuid();
            db.RegulatoryDataSnapshots.Add(new()
            {
                Id = legacyId, State = NewMexicoRldCapture.State, SourceName = "New Mexico full roster",
                SourceUrl = NewMexicoRldCapture.SourcePage, ParserVersion = NewMexicoRldCapture.ParserVersion,
                RetrievedAtUtc = archive.CapturedAtUtc, Status = RegulatorySnapshotStatuses.PendingReview
            });
            foreach (var (row, index) in archive.Rows.Select((row, index) => (row, index)))
            {
                db.RegulatorySourceRecords.Add(new()
                {
                    SnapshotId = legacyId, SourceRowNumber = index + 1,
                    LicenseNumber = row.Number, LicenseType = NewMexicoRldCapture.Categories[row.Category],
                    LicenseStatus = row.Status,
                    SourceRecordJson = JsonSerializer.Serialize(new { source = row.Source, holdReason = row.HoldReason })
                });
                if (row.HoldReason is not null) continue;
                if (row.Category == "firms")
                    db.RegulatoryFirms.Add(new()
                    {
                        SnapshotId = legacyId, State = NewMexicoRldCapture.State, LicenseNumber = row.Number,
                        LegalName = row.Holder, LicenseStatus = row.Status, LicenseRenewalDate = row.Expires
                    });
                else
                    db.RegulatoryLicensees.Add(new()
                    {
                        SnapshotId = legacyId, State = NewMexicoRldCapture.State, LicenseNumber = row.Number,
                        Name = row.Holder, LicenseType = NewMexicoRldCapture.Categories[row.Category],
                        SourceLicenseType = NewMexicoRldCapture.Categories[row.Category],
                        LicenseStatus = row.Status, LicenseRenewalDate = row.Expires
                    });
            }
            await db.SaveChangesAsync();

            var service = new NewMexicoRldCapture(db);
            var incrementalId = await service.ImportAsync(secondPath);
            Assert.False(await db.NewMexicoRosterSnapshots.AnyAsync(marker => marker.SnapshotId == legacyId));
            Assert.True(await db.NewMexicoRosterSnapshots.AnyAsync(marker => marker.SnapshotId == incrementalId));
            Assert.Equal(7, await db.NewMexicoRosterSources.CountAsync(member => member.SnapshotId == incrementalId));
            Assert.Equal(8, await db.RegulatorySourceRecords.CountAsync());
            Assert.Equal(6, await db.RegulatorySourceRecords.CountAsync(source => source.SnapshotId == legacyId));
        }
        finally { File.Delete(firstPath); File.Delete(secondPath); }
    }

    [Fact]
    public async Task CanonicalRosterSnapshotWithoutNativeEvidenceIsNotTreatedAsBaseline()
    {
        var path = CreateCapture();
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var archive = await NewMexicoRldCapture.ValidateAsync(path);
            var canonicalId = Guid.NewGuid();
            db.RegulatoryDataSnapshots.Add(new()
            {
                Id = canonicalId, State = NewMexicoRldCapture.State, SourceName = "New Mexico canonical roster",
                SourceUrl = NewMexicoRldCapture.SourcePage, ParserVersion = "canonical-roster-v1",
                RetrievedAtUtc = archive.CapturedAtUtc.AddDays(-1), Status = RegulatorySnapshotStatuses.PendingReview
            });
            foreach (var row in archive.Rows.Where(row => row.HoldReason is null))
            {
                if (row.Category == "firms")
                    db.RegulatoryFirms.Add(new()
                    {
                        SnapshotId = canonicalId, State = NewMexicoRldCapture.State, LicenseNumber = row.Number,
                        LegalName = row.Holder, LicenseStatus = row.Status, LicenseRenewalDate = row.Expires
                    });
                else
                    db.RegulatoryLicensees.Add(new()
                    {
                        SnapshotId = canonicalId, State = NewMexicoRldCapture.State, LicenseNumber = row.Number,
                        Name = row.Holder, LicenseType = NewMexicoRldCapture.Categories[row.Category],
                        SourceLicenseType = null, LicenseStatus = row.Status, LicenseRenewalDate = row.Expires
                    });
            }
            await db.SaveChangesAsync();

            var nativeId = await new NewMexicoRldCapture(db).ImportAsync(path);
            Assert.NotEqual(canonicalId, nativeId);
            Assert.Equal(6, await db.RegulatorySourceRecords.CountAsync());
            Assert.Equal(4, await db.RegulatoryLicensees.CountAsync());
            Assert.Equal(2, await db.RegulatoryFirms.CountAsync());
            Assert.Equal(6, await db.NewMexicoRosterSources.CountAsync(member => member.SnapshotId == nativeId));
            Assert.Equal(2, await db.NewMexicoRosterLicensees.CountAsync(member => member.SnapshotId == nativeId));
            Assert.Single(await db.NewMexicoRosterFirms.Where(member => member.SnapshotId == nativeId).ToListAsync());
            Assert.Empty(await db.RegulatorySourceRecords.Where(source => source.SnapshotId == canonicalId).ToListAsync());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ChangedSourceIdentityDoesNotReusePriorLicensee()
    {
        var firstPath = CreateCapture();
        var secondPath = CreateCapture(variant: "changed-id");
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var service = new NewMexicoRldCapture(db);
            var first = await service.ImportAsync(firstPath);
            var original = await db.RegulatoryLicensees.SingleAsync(row =>
                row.SnapshotId == first && row.LicenseType == "Qualifying Broker");
            var second = await service.ImportAsync(secondPath);
            var current = await (from member in db.NewMexicoRosterLicensees
                join person in db.RegulatoryLicensees on member.LicenseeId equals person.Id
                where member.SnapshotId == second && person.LicenseType == "Qualifying Broker"
                select person).SingleAsync();
            Assert.NotEqual(original.Id, current.Id);
            Assert.Equal(original.LicenseNumber, current.LicenseNumber);
        }
        finally { File.Delete(firstPath); File.Delete(secondPath); }
    }

    [Fact]
    public async Task CorruptBaselineSourceStopsChangedImport()
    {
        var firstPath = CreateCapture();
        var secondPath = CreateCapture(variant: "updated");
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var service = new NewMexicoRldCapture(db);
            await service.ImportAsync(firstPath);
            (await db.RegulatorySourceRecords.FirstAsync()).SourceRecordJson = "{";
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<InvalidDataException>(() => service.ImportAsync(secondPath));
            Assert.Equal(1, await db.RegulatoryDataSnapshots.CountAsync());
        }
        finally { File.Delete(firstPath); File.Delete(secondPath); }
    }

    [Fact]
    public async Task SwappedSourceIdentitiesDoNotReuseEachOthersLicensees()
    {
        var firstPath = CreateCapture(variant: "two-qualifying");
        var secondPath = CreateCapture(variant: "swapped-ids");
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var service = new NewMexicoRldCapture(db);
            var first = await service.ImportAsync(firstPath);
            var prior = await db.NewMexicoRosterLicensees.Where(member => member.SnapshotId == first)
                .Select(member => member.LicenseeId).ToListAsync();
            var second = await service.ImportAsync(secondPath);
            var current = await (from member in db.NewMexicoRosterLicensees
                join person in db.RegulatoryLicensees on member.LicenseeId equals person.Id
                where member.SnapshotId == second && person.LicenseType == "Qualifying Broker"
                select person.Id).ToListAsync();
            Assert.Equal(2, current.Count);
            Assert.DoesNotContain(current, prior.Contains);
        }
        finally { File.Delete(firstPath); File.Delete(secondPath); }
    }

    [Fact]
    public async Task MembershipMigrationPreservesLegacyRosterOnSyntheticDatabase()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var old = new RegulatoryDataSnapshot { State = "New Mexico", SourceName = "Legacy", SourceUrl = "https://example.invalid" };
        var person = new RegulatoryLicensee
        {
            Snapshot = old, State = "New Mexico", LicenseNumber = "1234", Name = "Synthetic",
            LicenseType = "Associate Broker"
        };
        db.RegulatoryDataSnapshots.Add(old);
        db.RegulatoryLicensees.Add(person);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""
            DROP TABLE NewMexicoRosterSources;
            DROP TABLE NewMexicoRosterLicensees;
            DROP TABLE NewMexicoRosterFirms;
            DROP TABLE NewMexicoRosterSnapshots;
            CREATE TABLE "__EFMigrationsHistory" ("MigrationId" TEXT NOT NULL PRIMARY KEY, "ProductVersion" TEXT NOT NULL);
            """);
        const string migration = "20261115121500_AddNewMexicoRosterSnapshotMemberships";
        foreach (var previous in db.Database.GetMigrations().Where(id => id != migration))
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ({previous}, {"8.0.0"})");

        await db.Database.MigrateAsync();

        Assert.True(await db.RegulatoryLicensees.AnyAsync(row => row.Id == person.Id && row.SnapshotId == old.Id));
        Assert.Empty(await db.NewMexicoRosterSnapshots.ToListAsync());
        Assert.Contains(migration, await db.Database.GetAppliedMigrationsAsync());
        await Assert.ThrowsAsync<NotSupportedException>(() => db.GetService<IMigrator>()
            .MigrateAsync("20261103125249_AddRegulatoryFirmIndustryAndLocations"));
        Assert.Contains(migration, await db.Database.GetAppliedMigrationsAsync());
    }

    private static string CreateCapture(bool drift = false, string variant = "baseline")
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
            "new-mexico-capture-" + Guid.NewGuid().ToString("N") + ".zip"));
        var entries = new List<NewMexicoCaptureEntry>();
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (category, type) in NewMexicoRldCapture.Categories)
        {
            foreach (var suffix in new[] { "primary", "repeat" })
            {
                var rows = category == "associate-broker"
                    ? variant == "updated"
                        ? new[] { Row("a", "001", "Person", type), Row("b", "001", "Other", type),
                            Row("c", "002", "", type), Row("d", "003", "New Person", type) }
                        : new[] { Row("a", "001", "Person", type), Row("b", "001", "Other", type),
                            Row("c", "002", "", type) }
                    : category == "qualifying-broker" && variant == "missing"
                        ? new[] { Row("q-new", "003", "Replacement", type) }
                        : category == "qualifying-broker" && variant is "two-qualifying" or "swapped-ids"
                        ? new[] { Row(variant == "swapped-ids" ? "q2" : category, category, "Holder", type),
                            Row(variant == "swapped-ids" ? category : "q2", "qualifying-broker-2", "Other Holder", type) }
                        : new[] { Row(category, category, "Holder", type) };
                if (variant == "updated" && category == "qualifying-broker")
                    rows[0]["Status"] = "Expired";
                if (variant == "changed-id" && category == "qualifying-broker")
                    rows[0]["Id"] = "replacement-id";
                if (drift && category == "associate-broker" && suffix == "repeat")
                    rows[0]["Status"] = "Expired";
                var data = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    actions = new[] { new { state = "SUCCESS", returnValue = new { returnValue = rows } } }
                });
                var name = $"{category}-{suffix}.json";
                Write(zip, name, data);
                entries.Add(new(category, name, data.Length, Convert.ToHexString(SHA256.HashData(data))));
            }
        }
        Write(zip, "manifest.json", JsonSerializer.SerializeToUtf8Bytes(
            new NewMexicoCaptureManifest(DateTime.UtcNow, entries.ToArray())));
        return path;
    }

    private static Dictionary<string, string> Row(string id, string number, string holder, string type) => new()
    {
        ["Id"] = id, ["Name"] = number, ["License_Holder_Name__c"] = holder,
        ["Regulatory_Authorization_Type_Name__c"] = type, ["Status"] = "Active", ["periodEnd__c"] = "2028-12-31"
    };

    private static void Write(ZipArchive zip, string name, byte[] data)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(data);
    }
}
