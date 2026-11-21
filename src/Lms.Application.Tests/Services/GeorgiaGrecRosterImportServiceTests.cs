using System.Net;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class GeorgiaGrecRosterImportServiceTests
{
    [Fact]
    public async Task CompleteTwoScopeCaptureImportsAllStatusesDatesAndDbaVariantsWithoutPriorRoster()
    {
        using var capture = new Capture();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var archive = await GeorgiaGrecRosterImportService.ValidateAsync(capture.Path);
        Assert.Equal(8, archive.Rows.Count);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(capture.Path))), archive.Hash);
        Assert.Equal(Capture.Retrieved, archive.RetrievedAtUtc);
        Assert.Single(GeorgiaGrecRosterImportService.Definitions);
        Assert.Equal(GeorgiaGrecRosterImportService.ZipFileName, GeorgiaGrecRosterImportService.Definitions[0].Name);
        Assert.Equal(GeorgiaGrecRosterImportService.ZipFileName, GeorgiaGrecRosterImportService.Definitions[0].RelativePath);
        Assert.Equal(1, GeorgiaGrecRosterImportService.Definitions[0].Columns);
        Assert.Equal(GeorgiaGrecRosterImportService.SourcePage, GeorgiaGrecRosterImportService.Definitions[0].Url);

        var service = new GeorgiaGrecRosterImportService(db);
        long staged = -1;
        var id = await service.ImportAsync(capture.Path, staged: n => staged = n);
        Assert.Equal(8, staged);
        Assert.Equal(id, await service.ImportAsync(capture.Path));
        Assert.Equal(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(
            GeorgiaGrecRosterImportService.ParserVersion + archive.Hash)).AsSpan(0, 16)), id);
        var snapshot = await db.RegulatoryDataSnapshots.SingleAsync();
        Assert.Equal(RegulatorySnapshotStatuses.Approved, snapshot.Status);
        Assert.Contains("NOT certified census", snapshot.SourceName);
        Assert.Contains("50-row cap", snapshot.SourceName);
        Assert.Contains("single-digit licenses unqueryable", snapshot.SourceName);
        Assert.True(snapshot.SourceName.Length <= 120);
        var people = await db.RegulatoryLicensees.OrderBy(p => p.LicenseNumber).ToListAsync();
        Assert.Equal(new[] { "ACTIVE", "INACTIVE", "LAPSED", "REVOKED" }, people.Select(p => p.LicenseStatus));
        Assert.Equal(new[] { "SLSP", "BRKR", "CAM", "SLSP" }, people.Select(p => p.SourceLicenseType));
        Assert.Equal(new[] { "Salesperson", "Broker", "Community Association Manager", "Salesperson" }, people.Select(p => p.LicenseType));
        Assert.Equal(new DateOnly(2028, 1, 31), people[0].LicenseRenewalDate);
        Assert.Null(people[3].LicenseRenewalDate);
        Assert.All(people, p =>
        {
            Assert.All(p.LicenseNumber, c => Assert.True(char.IsAsciiDigit(c)));
            Assert.Null(p.LicenseIssuedDate);
            Assert.Null(p.OriginalLicenseDate);
            Assert.Null(p.UpdateHours);
        });
        var firms = await db.RegulatoryFirms.OrderBy(f => f.LicenseNumber).ToListAsync();
        Assert.Equal(new[] { "ACTIVE", "CLOSED", "REVOKED" }, firms.Select(f => f.LicenseStatus));
        Assert.Null(firms[0].TradeName);
        Assert.Equal("ONLY DBA", firms[1].TradeName);
        Assert.Equal(new DateOnly(2028, 1, 31), firms[0].LicenseRenewalDate);
        Assert.Null(firms[2].LicenseRenewalDate);
        Assert.All(firms, f =>
        {
            Assert.Null(f.Address);
            Assert.Null(f.QualifyingBrokerName);
            Assert.Null(f.LicenseIssuedDate);
        });
        var sources = await db.RegulatorySourceRecords.OrderBy(r => r.SourceRowNumber).ToListAsync();
        Assert.Equal(8, sources.Count);
        Assert.Equal(Enumerable.Range(1, 8).Select(n => (long)n), sources.Select(r => r.SourceRowNumber));
        Assert.All(sources, r =>
        {
            Assert.Contains("Not a certified census", r.SourceRecordJson);
            Assert.Contains(archive.Hash, r.SourceRecordJson);
            Assert.Contains("\"prefix\":\"" + r.LicenseNumber![..2] + "\"", r.SourceRecordJson);
            Assert.Contains("\"retrievedAtUtc\"", r.SourceRecordJson);
            Assert.Contains("full JSON artifact", r.SourceRecordJson);
        });
        Assert.Contains(sources, r => r.SourceRecordJson.Contains("DBA TWO", StringComparison.Ordinal));
        Assert.False(await db.RegulatoryFirmLicenseeAffiliations.AnyAsync());
        Assert.False(await db.RegulatoryFirmLocations.AnyAsync());
        Assert.True(File.Exists(capture.Path));
    }

    [Fact]
    public async Task NativeWrapperVerifiesManifestAndReportsUniqueRows()
    {
        using var capture = new Capture();
        capture.WriteManifest();
        long reportedRows = -1;
        long reportedBytes = -1;
        var manifest = await GeorgiaGrecRosterImportService.ValidateBulkArchiveAsync(capture.Root,
            progress: (file, rows, bytes) =>
            {
                Assert.Equal(GeorgiaGrecRosterImportService.FileName, file);
                reportedRows = rows;
                reportedBytes = bytes;
            });
        Assert.Equal(8, reportedRows);
        Assert.Equal(new FileInfo(capture.Path).Length, reportedBytes);
        Assert.Single(manifest);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var importer = new GeorgiaGrecRosterImportService(db);
        Assert.Equal(await importer.ImportAsync(capture.Path), await importer.ImportBulkArchiveAsync(capture.Root));
        Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync());
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("rows")]
    [InlineData("bytes")]
    [InlineData("columns")]
    [InlineData("source")]
    [InlineData("future")]
    [InlineData("file")]
    public async Task NativeWrapperRejectsInvalidManifest(string failure)
    {
        using var capture = new Capture();
        capture.WriteManifest(failure);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GeorgiaGrecRosterImportService.ValidateBulkArchiveAsync(capture.Root));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("bytes")]
    [InlineData("challenge")]
    [InlineData("future")]
    [InlineData("timestamp")]
    [InlineData("duplicate-query")]
    [InlineData("missing-scope")]
    [InlineData("orphan")]
    [InlineData("incomplete")]
    [InlineData("source")]
    [InlineData("null-query")]
    [InlineData("name-conflict")]
    [InlineData("type-conflict")]
    [InlineData("status-conflict")]
    [InlineData("date-conflict")]
    [InlineData("firm-conflict")]
    public async Task InvalidCaptureCannotValidateOrPublish(string failure)
    {
        using var capture = new Capture();
        var queries = capture.Queries.ToList();
        switch (failure)
        {
            case "hash": queries[0] = queries[0] with { Sha256 = new string('0', 64) }; break;
            case "bytes": queries[0] = queries[0] with { Bytes = queries[0].Bytes + 1 }; break;
            case "challenge": queries[0] = Query("RE-PR", "10", "<h1>Verify you are human</h1>No records found."); break;
            case "future": queries[0] = queries[0] with { RetrievedAtUtc = DateTime.UtcNow.AddDays(1) }; break;
            case "timestamp": queries[0] = queries[0] with { RetrievedAtUtc = default }; break;
            case "duplicate-query": queries.Add(queries[0]); break;
            case "missing-scope": queries.RemoveAt(1); break;
            case "orphan": queries.Add(Query("RE-PR", "999", "No records found.")); break;
            case "null-query": queries.Add(null!); break;
            case "name-conflict":
            case "type-conflict":
            case "status-conflict":
            case "date-conflict":
                var person = Person("100", "ACTIVE");
                person.Fields[failure switch
                {
                    "name-conflict" => 0, "type-conflict" => 2, "status-conflict" => 3, _ => 4
                }] = failure switch
                {
                    "name-conflict" => "Different person", "type-conflict" => "BRKR",
                    "status-conflict" => "INACTIVE", _ => "02/28/2028"
                };
                person = person with { History = History("100", person.Fields[2]) };
                queries[0] = Query("RE-PR", "10", Html("RE-PR", [Person("100", "ACTIVE"), person]));
                break;
            case "firm-conflict":
                var firm = Firm("10", "ACTIVE", "SECOND");
                firm.Fields[0] = "Different firm";
                queries[1] = Query("Company", "10", Html("Company", [Firm("10", "ACTIVE"), firm]));
                break;
        }
        capture.Write(queries.ToArray(), complete: failure != "incomplete",
            source: failure == "source" ? "https://example.invalid" : GeorgiaGrecRosterImportService.SourcePage);
        await Assert.ThrowsAsync<InvalidDataException>(() => GeorgiaGrecRosterImportService.ValidateAsync(capture.Path));
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => new GeorgiaGrecRosterImportService(db).ImportAsync(capture.Path));
        Assert.False(await db.RegulatoryDataSnapshots.AnyAsync());
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("prefix")]
    [InlineData("number")]
    [InlineData("headers")]
    [InlineData("history")]
    [InlineData("unsupported-type")]
    [InlineData("date")]
    [InlineData("width")]
    [InlineData("cap")]
    [InlineData("empty-unverified")]
    [InlineData("challenge-with-table")]
    public void ParserRejectsMalformedOrUntrustedResults(string failure)
    {
        var row = Person("100", "ACTIVE");
        var kind = failure == "kind" ? "Individual" : "RE-PR";
        var prefix = failure == "prefix" ? "99" : "10";
        if (failure == "number") row.Fields[1] = "GA100";
        if (failure == "history") row = row with { History = History("100", "BRKR") };
        if (failure == "unsupported-type")
        {
            row.Fields[2] = "ABRK";
            row = row with { History = History("100", "ABRK") };
        }
        if (failure == "date") row.Fields[4] = "02/30/2028";
        if (failure == "width") row = row with { Fields = row.Fields[..^1] };
        var html = Html("RE-PR", failure == "cap" ? Enumerable.Repeat(row, 51).ToArray() : [row]);
        if (failure == "headers") html = html.Replace("Full Name", "Changed");
        if (failure == "empty-unverified") html = "<form>Please log in</form>";
        if (failure == "challenge-with-table") html += "<div>Access denied</div>";
        Assert.Throws<InvalidDataException>(() => GeorgiaGrecRosterImportService.Parse(kind, prefix, html));
    }

    [Fact]
    public async Task SaturatedPrefixRequiresAllTenChildrenAndDeduplicatesOverlappingObservations()
    {
        using var capture = new Capture();
        var rootRows = Enumerable.Range(1000, 50).Select(n => Person(n.ToString(), "ACTIVE")).ToArray();
        var queries = Forest(rootRows, []).ToList();
        capture.Write(queries.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => GeorgiaGrecRosterImportService.ValidateAsync(capture.Path));
        foreach (var digit in "0123456789")
        {
            var rows = rootRows.Where(r => r.Fields[1].StartsWith("10" + digit, StringComparison.Ordinal)).ToArray();
            queries.Add(Query("RE-PR", "10" + digit, rows.Length == 0 ? "No records found." : Html("RE-PR", rows)));
        }
        capture.Write(queries.ToArray());
        Assert.Equal(50, (await GeorgiaGrecRosterImportService.ValidateAsync(capture.Path)).Rows.Count);
        capture.WriteManifest(rows: 50);
        Assert.Single(await GeorgiaGrecRosterImportService.ValidateBulkArchiveAsync(capture.Root));
        queries.RemoveAt(queries.Count - 1);
        capture.Write(queries.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => GeorgiaGrecRosterImportService.ValidateAsync(capture.Path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("9")]
    [InlineData("01")]
    public async Task BlankAndLeadingZeroPrefixesAreRejectedEvenWithExplicitEmptyResults(string prefix)
    {
        using var capture = new Capture();
        const string html = "No records found.";
        Assert.Throws<InvalidDataException>(() => GeorgiaGrecRosterImportService.Parse("RE-PR", prefix, html));
        capture.Write(capture.Queries.Append(Query("RE-PR", prefix, html)).ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => GeorgiaGrecRosterImportService.ValidateAsync(capture.Path));
        Assert.Throws<InvalidDataException>(() => GeorgiaGrecRosterImportService.Parse("RE-PR", prefix,
            "Search criteria must be entered."));
    }

    [Theory]
    [InlineData("RE-PR")]
    [InlineData("Company")]
    public async Task BothScopesRequireEveryPositiveRoot(string kind)
    {
        using var capture = new Capture();
        var queries = capture.Queries.Where(q => q.Kind != kind || q.Prefix != "99")
            .Append(Query(kind, "888", "No records found.")).ToArray();
        capture.Write(queries);
        await Assert.ThrowsAsync<InvalidDataException>(() => GeorgiaGrecRosterImportService.ValidateAsync(capture.Path));
    }

    [Fact]
    public async Task OlderSamplePeopleAndFirmEvidenceAreNotReintroducedAsFresh()
    {
        using var capture = new Capture();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var old = Snapshot(GeorgiaIndividualSampleImportService.ParserVersion);
        db.AddRange(old, new RegulatoryLicensee
        {
            SnapshotId = old.Id, State = "Georgia", LicenseNumber = "999", Name = "Older sample person"
        }, new RegulatoryFirm
        {
            SnapshotId = old.Id, State = "Georgia", LicenseNumber = "999", LegalName = "Older closed firm",
            LicenseStatus = "CLOSED"
        });
        await db.SaveChangesAsync();
        var service = new GeorgiaGrecRosterImportService(db);
        var id = await service.ImportAsync(capture.Path);
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == id)).Status);
        Assert.False(await db.RegulatoryLicensees.AnyAsync(p => p.SnapshotId == id && p.LicenseNumber == "999"));
        Assert.False(await db.RegulatoryFirms.AnyAsync(f => f.SnapshotId == id && f.LicenseNumber == "999"));
        Assert.True(await db.RegulatoryLicensees.AnyAsync(p => p.SnapshotId == old.Id));
        Assert.True(await db.RegulatoryFirms.AnyAsync(f => f.SnapshotId == old.Id));
        Assert.Equal(id, await service.ImportAsync(capture.Path));
        Assert.Equal(old.Id, (await new RegulatoryDirectoryService(db, new AuditLogService(db))
            .GetLatestApprovedSnapshotAsync("Georgia"))!.Id);
    }

    [Theory]
    [InlineData(GeorgiaGrecRosterImportService.ParserVersion, 5, RegulatorySnapshotStatuses.PendingReview)]
    [InlineData(GeorgiaGrecRosterImportService.ParserVersion, 4, RegulatorySnapshotStatuses.Approved)]
    [InlineData(GeorgiaIndividualSampleImportService.ParserVersion, 5, RegulatorySnapshotStatuses.Approved)]
    public async Task SameParserPeopleDecreaseRequiresReviewButOlderSampleDoesNot(string parser, int previousPeople, string status)
    {
        using var capture = new Capture();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var old = Snapshot(parser);
        db.RegulatoryDataSnapshots.Add(old);
        for (var n = 0; n < previousPeople; n++)
            db.RegulatoryLicensees.Add(new()
            {
                SnapshotId = old.Id, State = "Georgia", Name = "Older person", LicenseNumber = (100 + n).ToString()
            });
        await db.SaveChangesAsync();
        var id = await new GeorgiaGrecRosterImportService(db).ImportAsync(capture.Path);
        Assert.Equal(status, (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == id)).Status);
        Assert.Equal(previousPeople, await db.RegulatoryLicensees.CountAsync(p => p.SnapshotId == old.Id));
    }

    [Fact]
    public async Task ExactlyTenPercentDecreaseRequiresReviewAndDoesNotReplacePublishedSnapshot()
    {
        using var capture = new Capture();
        capture.Write(Forest(Enumerable.Range(100, 9).Select(n => Person(n.ToString(), "ACTIVE")).ToArray(), []));
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var old = Snapshot(GeorgiaGrecRosterImportService.ParserVersion);
        db.Add(old);
        for (var n = 0; n < 10; n++)
            db.Add(new RegulatoryLicensee { SnapshotId = old.Id, State = "Georgia", Name = "Person", LicenseNumber = (100 + n).ToString() });
        await db.SaveChangesAsync();
        var service = new GeorgiaGrecRosterImportService(db);
        var id = await service.ImportAsync(capture.Path);
        Assert.Equal(id, await service.ImportAsync(capture.Path));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == id)).Status);
        Assert.Equal(old.Id, (await new RegulatoryDirectoryService(db, new AuditLogService(db))
            .GetLatestApprovedSnapshotAsync("Georgia"))!.Id);
    }

    [Fact]
    public async Task ZipAndLegacyJsonProduceEquivalentRowsAndKeepMetadataOnlyProvenance()
    {
        using var capture = new Capture();
        capture.WriteZip();
        var json = await GeorgiaGrecRosterImportService.ValidateAsync(capture.Path);
        var zip = await GeorgiaGrecRosterImportService.ValidateAsync(capture.ZipPath);
        Assert.Equal(JsonSerializer.Serialize(json.Rows), JsonSerializer.Serialize(zip.Rows));
        Assert.Equal(json.RetrievedAtUtc, zip.RetrievedAtUtc);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(capture.ZipPath))), zip.Hash);
        Assert.NotEqual(json.Hash, zip.Hash);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var importer = new GeorgiaGrecRosterImportService(db);
        var id = await importer.ImportAsync(capture.ZipPath);
        Assert.Equal(id, await importer.ImportAsync(capture.ZipPath));
        Assert.Equal(4, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(3, await db.RegulatoryFirms.CountAsync());
        var records = await db.RegulatorySourceRecords.ToListAsync();
        Assert.Equal(8, records.Count);
        Assert.All(records, record =>
        {
            using var document = JsonDocument.Parse(record.SourceRecordJson);
            Assert.Equal(GeorgiaGrecRosterImportService.ZipFileName, document.RootElement.GetProperty("artifact").GetString());
            foreach (var query in document.RootElement.GetProperty("queries").EnumerateArray())
            {
                Assert.False(query.TryGetProperty("html", out _));
                Assert.StartsWith("queries/", query.GetProperty("file").GetString());
                Assert.True(query.GetProperty("bytes").GetInt64() > 0);
                Assert.Equal(64, query.GetProperty("sha256").GetString()!.Length);
            }
        });
        Assert.Null((await db.RegulatoryFirms.SingleAsync(f => f.LicenseNumber == "10")).TradeName);
        Assert.False(await db.RegulatoryFirmLicenseeAffiliations.AnyAsync());
        Assert.False(await db.RegulatoryFirmLocations.AnyAsync());
    }

    [Fact]
    public async Task NativeWrapperAcceptsSingleZipAndValidatesCompressedHashAndUniqueCount()
    {
        using var capture = new Capture();
        capture.WriteZip();
        capture.WriteManifest(zip: true);
        var entries = await GeorgiaGrecRosterImportService.ValidateBulkArchiveAsync(capture.Root);
        Assert.Equal(GeorgiaGrecRosterImportService.ZipFileName, Assert.Single(entries).File);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var importer = new GeorgiaGrecRosterImportService(db);
        Assert.Equal(await importer.ImportAsync(capture.ZipPath), await importer.ImportBulkArchiveAsync(capture.Root));
        capture.WriteManifest("hash", zip: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => GeorgiaGrecRosterImportService.ValidateBulkArchiveAsync(capture.Root));
        capture.WriteManifest("rows", zip: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => GeorgiaGrecRosterImportService.ValidateBulkArchiveAsync(capture.Root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArchiveFolderSupportsLegacyJsonAndZipRegardlessOfDefaultDefinition(bool zip)
    {
        using var capture = new Capture();
        if (zip) capture.WriteZip();
        capture.WriteManifest(zip: zip);
        var expectedFile = zip ? GeorgiaGrecRosterImportService.ZipFileName : GeorgiaGrecRosterImportService.FileName;
        var entries = await GeorgiaGrecRosterImportService.ValidateBulkArchiveAsync(capture.Root);
        Assert.Equal(expectedFile, Assert.Single(entries).File);
        Assert.Equal(8, entries[0].Rows);
        Assert.Equal(GeorgiaGrecRosterImportService.ZipFileName, Assert.Single(GeorgiaGrecRosterImportService.Definitions).Name);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var importer = new GeorgiaGrecRosterImportService(db);
        var id = await importer.ImportBulkArchiveAsync(capture.Root);
        Assert.Equal(id, await importer.ImportAsync(zip ? capture.ZipPath : capture.Path));
        Assert.Equal(4, await db.RegulatoryLicensees.CountAsync(p => p.SnapshotId == id));
        Assert.Equal(3, await db.RegulatoryFirms.CountAsync(f => f.SnapshotId == id));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("bytes")]
    [InlineData("future")]
    [InlineData("kind")]
    [InlineData("blank-prefix")]
    [InlineData("leading-zero")]
    [InlineData("duplicate-query")]
    [InlineData("duplicate-entry")]
    [InlineData("missing-entry")]
    [InlineData("unsafe-path")]
    [InlineData("backslash-path")]
    [InlineData("wrong-file")]
    [InlineData("unreferenced")]
    [InlineData("missing-root")]
    [InlineData("orphan")]
    [InlineData("saturated")]
    [InlineData("challenge")]
    [InlineData("schema")]
    [InlineData("conflict")]
    [InlineData("utf8")]
    [InlineData("response-oversized")]
    [InlineData("manifest-oversized")]
    [InlineData("malformed-manifest")]
    [InlineData("missing-manifest")]
    [InlineData("incomplete")]
    [InlineData("source")]
    [InlineData("null-query")]
    [InlineData("null-queries")]
    [InlineData("too-many-queries")]
    public async Task ZipRejectsUntrustedOrIncompleteEvidenceBeforePublishing(string failure)
    {
        using var capture = new Capture();
        capture.WriteZip(failure: failure);
        await Assert.ThrowsAsync<InvalidDataException>(() => GeorgiaGrecRosterImportService.ValidateAsync(capture.ZipPath));
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => new GeorgiaGrecRosterImportService(db).ImportAsync(capture.ZipPath));
        Assert.False(await db.RegulatoryDataSnapshots.AnyAsync());
    }

    [Fact]
    public async Task ZipStreamsMoreThanLegacySizeLimitWithoutRetainingResponseHtml()
    {
        using var capture = new Capture();
        capture.WriteZip(paddingBytes: 3 * 1024 * 1024);
        Assert.True(new FileInfo(capture.ZipPath).Length < 4 * 1024 * 1024);
        var archive = await GeorgiaGrecRosterImportService.ValidateAsync(capture.ZipPath);
        Assert.Equal(8, archive.Rows.Count);
        Assert.DoesNotContain("html", JsonSerializer.Serialize(archive, GeorgiaGrecRosterImportService.JsonOptions),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ZipSupportsCoverageTreeBeyondLegacyTwentyThousandQueryLimit()
    {
        using var capture = new Capture();
        var queries = Forest([], []).ToDictionary(q => (q.Kind, q.Prefix));
        var pending = new Queue<string>(Enumerable.Range(10, 90).Select(n => n.ToString()));
        for (var split = 0; split < 2000; split++)
        {
            var prefix = pending.Dequeue();
            var rows = Enumerable.Range(100, 50).Select(n => Person(prefix + n, "ACTIVE")).ToArray();
            queries[("RE-PR", prefix)] = Query("RE-PR", prefix, Html("RE-PR", rows));
            foreach (var digit in "0123456789")
            {
                var child = prefix + digit;
                pending.Enqueue(child);
                queries.Add(("RE-PR", child), Query("RE-PR", child, "No records found."));
            }
        }
        Assert.Equal(20180, queries.Count);
        capture.WriteZip(queries.Values.ToArray());
        Assert.NotEmpty((await GeorgiaGrecRosterImportService.ValidateAsync(capture.ZipPath)).Rows);
        capture.Write(queries.Values.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => GeorgiaGrecRosterImportService.ValidateAsync(capture.Path));
    }

    [Fact]
    public async Task ZipRejectsMoreThanOneHundredThousandEntries()
    {
        using var capture = new Capture();
        using (var zip = ZipFile.Open(capture.ZipPath, ZipArchiveMode.Create))
        {
            for (var i = 0; i <= 100000; i++) zip.CreateEntry($"queries/RE-PR-{100000 + i}.html");
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => GeorgiaGrecRosterImportService.ValidateAsync(capture.ZipPath));
    }

    [Fact]
    public async Task ZipReviewPreservesPriorEvidenceWhenPublishedNumberedFirmIsMissing()
    {
        using var capture = new Capture();
        capture.WriteZip();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var old = Snapshot(GeorgiaGrecRosterImportService.ParserVersion);
        db.AddRange(old, new RegulatoryFirm
        {
            SnapshotId = old.Id, State = "Georgia", LicenseNumber = "999", LegalName = "Prior firm", LicenseStatus = "CLOSED"
        });
        await db.SaveChangesAsync();
        var importer = new GeorgiaGrecRosterImportService(db);
        var id = await importer.ImportAsync(capture.ZipPath);
        Assert.Equal(id, await importer.ImportAsync(capture.ZipPath));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == id)).Status);
        Assert.True(await db.RegulatoryFirms.AnyAsync(f => f.SnapshotId == old.Id && f.LicenseNumber == "999"));
        Assert.False(await db.RegulatoryFirms.AnyAsync(f => f.SnapshotId == id && f.LicenseNumber == "999"));
        Assert.Equal(old.Id, (await new RegulatoryDirectoryService(db, new AuditLogService(db))
            .GetLatestApprovedSnapshotAsync("Georgia"))!.Id);
    }

    [Fact]
    public async Task ZipRejectsExpandedAggregateAboveEightGiBEvenWhenCompressedFileIsSmall()
    {
        using var capture = new Capture();
        using (var zip = ZipFile.Open(capture.ZipPath, ZipArchiveMode.Create))
        {
            zip.CreateEntry(GeorgiaGrecRosterImportService.FileName);
            for (var i = 0; i < 2048; i++) zip.CreateEntry($"queries/RE-PR-{100000 + i}.html");
        }
        var bytes = await File.ReadAllBytesAsync(capture.ZipPath);
        // Declare bounded individual entries whose aggregate exceeds the archive expansion limit.
        for (var i = 0; i <= bytes.Length - 46; i++)
        {
            if (BitConverter.ToUInt32(bytes, i) != 0x02014b50) continue;
            BitConverter.GetBytes(4 * 1024 * 1024).CopyTo(bytes, i + 24);
            var nameLength = BitConverter.ToUInt16(bytes, i + 28);
            var extraLength = BitConverter.ToUInt16(bytes, i + 30);
            var commentLength = BitConverter.ToUInt16(bytes, i + 32);
            i += 45 + nameLength + extraLength + commentLength;
        }
        await File.WriteAllBytesAsync(capture.ZipPath, bytes);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => GeorgiaGrecRosterImportService.ValidateAsync(capture.ZipPath));
        Assert.Contains("8 GiB", error.Message);
    }

    [Fact]
    public async Task ZipHonorsCancellationAndRejectsTruncation()
    {
        using var capture = new Capture();
        capture.WriteZip();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GeorgiaGrecRosterImportService.ValidateAsync(capture.ZipPath, cancelled.Token));
        await using (var stream = File.OpenWrite(capture.ZipPath)) stream.SetLength(stream.Length - 20);
        await Assert.ThrowsAsync<InvalidDataException>(() => GeorgiaGrecRosterImportService.ValidateAsync(capture.ZipPath));
    }

    private static ApplicationDbContext CreateDb(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);

    private static RegulatoryDataSnapshot Snapshot(string parser) => new()
    {
        State = "Georgia", SourceName = "Prior published evidence", SourceUrl = GeorgiaGrecRosterImportService.SourcePage,
        ParserVersion = parser, RetrievedAtUtc = DateTime.UtcNow.AddDays(-1), ActivatedAtUtc = DateTime.UtcNow.AddDays(-1),
        Status = RegulatorySnapshotStatuses.Approved
    };

    private static string History(string number, string type) =>
        $"/Account/ViewHistoryCertification?pAuthorizationNumber={number}&pAuthorizationType={type}";

    private static GeorgiaRosterRow Person(string number, string status, string type = "SLSP", string date = "01/31/2028") =>
        new("RE-PR", ["Person " + number, number, type, status, date, "Published firm", "Agent", "History"], History(number, type));

    private static GeorgiaRosterRow Firm(string number, string status, string dba = "", string date = "01/31/2028") =>
        new("Company", ["Firm " + number, "Atlanta", number, status, date, "555-0100", "public@example.invalid",
            dba, "5", "101", "History"], History(number, "BKFM"));

    private static string Html(string kind, GeorgiaRosterRow[] rows)
    {
        string[] headers = kind == "RE-PR"
            ? ["Full Name", "License", "License Type", "License Status", "Renewal Due Date", "Firm Name", "Firm Role", "History"]
            : ["Firm Name", "Firm Location", "License", "License Status", "Renewal Due Date", "Phone", "Email",
                "DBAName", "# of Active Agents", "Broker's License #", "History"];
        return "<table><thead><tr>" + string.Concat(headers.Select(h => "<th>" + WebUtility.HtmlEncode(h) + "</th>"))
            + "</tr></thead><tbody>" + string.Concat(rows.Select(r => "<tr>"
                + string.Concat(r.Fields.Select((f, index) => "<td>" + (index == r.Fields.Length - 1
                    ? "<a href=\"" + WebUtility.HtmlEncode(r.History) + "\">" + WebUtility.HtmlEncode(f) + "</a>"
                    : WebUtility.HtmlEncode(f)) + "</td>")) + "</tr>")) + "</tbody></table>";
    }

    private static GeorgiaRosterQuery Query(string kind, string prefix, string html) =>
        new(kind, prefix, Capture.Retrieved, html, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html))),
            Encoding.UTF8.GetByteCount(html));

    private static GeorgiaRosterQuery[] Forest(GeorgiaRosterRow[] people, GeorgiaRosterRow[] firms) =>
        Enumerable.Range(10, 90).Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture))
        .SelectMany(prefix => new[] { "RE-PR", "Company" }.Select(kind =>
        {
            var rows = (kind == "RE-PR" ? people : firms)
                .Where(r => r.Fields[kind == "RE-PR" ? 1 : 2].StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            return Query(kind, prefix, rows.Length == 0 ? "No records found." : Html(kind, rows));
        })).ToArray();

    private sealed class Capture : IDisposable
    {
        public static readonly DateTime Retrieved = DateTime.UtcNow.AddMinutes(-1);
        public string Root { get; } = System.IO.Path.Combine(Directory.GetCurrentDirectory(), ".georgia-roster-tests-" + Guid.NewGuid().ToString("N"));
        public string Path => System.IO.Path.Combine(Root, GeorgiaGrecRosterImportService.FileName);
        public string ZipPath => System.IO.Path.Combine(Root, GeorgiaGrecRosterImportService.ZipFileName);
        public GeorgiaRosterQuery[] Queries { get; } = Forest(
            [Person("100", "ACTIVE"), Person("101", "INACTIVE", "BRKR"),
                Person("102", "LAPSED", "CAM"), Person("103", "REVOKED", "SLSP", "")],
            [Firm("10", "ACTIVE", "DBA ONE"), Firm("10", "ACTIVE", "DBA TWO"),
                Firm("20", "CLOSED", "ONLY DBA"), Firm("30", "REVOKED", date: "")]);

        public Capture()
        {
            Directory.CreateDirectory(Root);
            Write(Queries);
        }

        public void Write(GeorgiaRosterQuery[] queries, bool complete = true, string? source = null) =>
            File.WriteAllText(Path, JsonSerializer.Serialize(new GeorgiaRosterCapture(
                source ?? GeorgiaGrecRosterImportService.SourcePage, complete, queries), GeorgiaGrecRosterImportService.JsonOptions));

        public void WriteZip(GeorgiaRosterQuery[]? queries = null, string? failure = null, int paddingBytes = 0)
        {
            var original = (queries ?? Queries).ToList();
            if (failure == "orphan") original.Add(Query("RE-PR", "999", "No records found."));
            if (failure == "missing-root") original.RemoveAll(q => q.Kind == "Company" && q.Prefix == "99");
            if (failure == "saturated") original[0] = Query("RE-PR", "10",
                Html("RE-PR", Enumerable.Range(1000, 50).Select(n => Person(n.ToString(), "ACTIVE")).ToArray()));
            if (failure == "conflict")
            {
                var changed = Person("100", "REVOKED");
                original[0] = Query("RE-PR", "10", Html("RE-PR", [Person("100", "ACTIVE"), changed]));
            }
            if (failure == "challenge") original[0] = Query("RE-PR", "10", "Access denied. No records found.");
            if (failure == "schema") original[0] = Query("RE-PR", "10", original[0].Html.Replace("Full Name", "Changed"));
            using var zip = ZipFile.Open(ZipPath, ZipArchiveMode.Create);
            var evidence = new List<GeorgiaRosterEvidence>();
            foreach (var (query, index) in original.Select((q, i) => (q, i)))
            {
                var raw = Encoding.UTF8.GetBytes(query.Html + (paddingBytes == 0 ? "" : "<!--" + new string('x', paddingBytes) + "-->"));
                if (index == 0 && failure == "utf8") raw = [0xff, 0xfe, 0xff];
                if (index == 0 && failure == "response-oversized") raw = new byte[4 * 1024 * 1024 + 1];
                var file = $"queries/{query.Kind}-{query.Prefix}.html";
                if (index == 0 && failure == "unsafe-path") file = "../" + file;
                if (index == 0 && failure == "backslash-path") file = file.Replace('/', '\\');
                var item = new GeorgiaRosterEvidence(query.Kind, query.Prefix, query.RetrievedAtUtc, file,
                    Convert.ToHexString(SHA256.HashData(raw)), raw.Length);
                if (index == 0)
                {
                    item = failure switch
                    {
                        "hash" => item with { Sha256 = new string('0', 64) },
                        "bytes" => item with { Bytes = raw.Length + 1 },
                        "future" => item with { RetrievedAtUtc = DateTime.UtcNow.AddDays(1) },
                        "kind" => item with { Kind = "Individual" },
                        "blank-prefix" => item with { Prefix = "" },
                        "leading-zero" => item with { Prefix = "01" },
                        "wrong-file" => item with { File = "queries/RE-PR-99.html" },
                        _ => item
                    };
                }
                evidence.Add(item);
                if (index != 0 || failure != "missing-entry") WriteEntry(zip, file, raw);
                if (index == 0 && failure == "duplicate-entry") WriteEntry(zip, file, raw);
            }
            if (failure == "duplicate-query") evidence.Add(evidence[0]);
            if (failure == "too-many-queries")
                while (evidence.Count <= 100000) evidence.Add(evidence[0]);
            if (failure == "null-query") evidence[0] = null!;
            if (failure == "unreferenced") WriteEntry(zip, "queries/RE-PR-999.html", Encoding.UTF8.GetBytes("No records found."));
            if (failure == "missing-manifest") return;
            if (failure == "manifest-oversized")
            {
                using var output = zip.CreateEntry(GeorgiaGrecRosterImportService.FileName, CompressionLevel.Fastest).Open();
                var buffer = new byte[1024 * 1024];
                for (var i = 0; i < 65; i++) output.Write(buffer);
                return;
            }
            var manifest = new GeorgiaRosterZipCapture(
                failure == "source" ? "https://example.invalid" : GeorgiaGrecRosterImportService.SourcePage,
                failure != "incomplete", failure == "null-queries" ? null! : evidence.ToArray());
            WriteEntry(zip, GeorgiaGrecRosterImportService.FileName,
                Encoding.UTF8.GetBytes(failure == "malformed-manifest" ? "{" :
                    JsonSerializer.Serialize(manifest, GeorgiaGrecRosterImportService.JsonOptions)));
        }

        private static void WriteEntry(ZipArchive zip, string name, byte[] bytes)
        {
            using var stream = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
            stream.Write(bytes);
        }

        public void WriteManifest(string? failure = null, long rows = 8, bool zip = false)
        {
            var bytes = File.ReadAllBytes(zip ? ZipPath : Path);
            var entry = new FloridaBulkManifestEntry(
                failure == "file" ? "wrong.json" : zip ? GeorgiaGrecRosterImportService.ZipFileName : GeorgiaGrecRosterImportService.FileName,
                failure == "rows" ? rows + 1 : rows, failure == "bytes" ? bytes.Length + 1 : bytes.Length,
                failure == "hash" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(bytes)),
                failure == "source" ? "https://example.invalid" : GeorgiaGrecRosterImportService.SourcePage,
                failure == "future" ? DateTimeOffset.UtcNow.AddDays(1) : DateTimeOffset.UtcNow,
                "Free public all-status prefix lookup", new() { [failure == "columns" ? "8" : "1"] = rows });
            File.WriteAllText(System.IO.Path.Combine(Root, "manifest.json"),
                JsonSerializer.Serialize(new[] { entry }, GeorgiaGrecRosterImportService.JsonOptions));
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
