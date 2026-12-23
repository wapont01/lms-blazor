using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Web.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class PennsylvaniaCollectorTests
{
    [Fact]
    public void Detail_circuit_breaker_counts_only_errors_in_the_rolling_window()
    {
        var breaker = new PennsylvaniaDetailCircuitBreaker();
        var start = DateTimeOffset.UnixEpoch;
        Assert.False(breaker.RecordServerError(start));
        for (var minute = 8; minute <= 11; minute++)
            Assert.False(breaker.RecordServerError(start.AddMinutes(minute)));

        Assert.True(breaker.RecordServerError(start.AddMinutes(12)));
        breaker.Reset();
        Assert.False(breaker.RecordServerError(start.AddMinutes(17)));
    }

    [Fact]
    public void Failed_detail_cooldown_check_stops_collection_without_outer_retry()
    {
        var pause = PennsylvaniaDetailCircuitBreaker.Pause("HTTP 500");

        Assert.False(ScrapingCollectorKit.IsTransientScrapeError(pause));
        Assert.False(CollectionRequestRecovery.IsRecoverable(pause, CancellationToken.None));
        Assert.Contains("HTTP 500", pause.Message);
        Assert.Contains("checkpoints are retained", pause.Message);
    }

    [Fact]
    public void Detail_progress_distinguishes_checkpoint_indexing_from_live_lookups()
    {
        var tracker = ScrapingCollectorKit.TrackDetailIndex("Pennsylvania PALS", 4);
        tracker.MarkReused();
        tracker.MarkReused();
        var indexing = tracker.Message(2, 0);
        tracker.MarkFetched();
        var live = tracker.Message(3, 0);

        Assert.Contains("indexing saved detail checkpoints: 2/4 scanned, 2 reused", indexing);
        Assert.Contains("3/4 scanned; 1 fetched live this run, 2 reused", live);
        Assert.DoesNotContain("indexing", live);
    }

    [Fact]
    public void Progress_heartbeat_throttles_local_indexing_reports()
    {
        var heartbeat = new ProgressHeartbeat(TimeSpan.FromHours(1));

        Assert.True(heartbeat.Due());
        Assert.False(heartbeat.Due());
    }

    [Fact]
    public async Task Listing_restore_marks_only_current_completed_partitions_for_fast_resume()
    {
        var root = Path.Combine(Path.GetTempPath(), "lms-pa-listing-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var now = DateTime.UtcNow;
        var valid = "Person:Salesperson:Adams:A";
        var empty = "Person:Salesperson:Adams:B";
        var stale = "Person:Salesperson:Adams:C";
        var partial = "Person:Salesperson:Adams:D";
        try
        {
            await SavePartition(valid, now, [Individual("RS100001")]);
            await SavePartition(empty, now, []);
            await SavePartition(stale, now.AddDays(-8), [Individual("RS100002")]);
            await SavePartition(partial, now, [Individual("RS100003")], ".progress.json");
            var rows = new Dictionary<string, PennsylvaniaPalsRow>();
            var restored = new HashSet<string>();
            var messages = new List<string>();

            await PennsylvaniaPalsBulkRosterProvider.RestoreSavedRowsAsync(root, rows,
                new Dictionary<string, int>(), new HashSet<string>(), now.AddDays(-7),
                CancellationToken.None, restored, (message, _, _) => messages.Add(message));

            Assert.Equal(new[] { valid, empty }, restored.Order(StringComparer.Ordinal));
            Assert.Equal("RS100001", Assert.Single(rows).Key);
            Assert.Contains(messages, message => message.Contains("0/3 scanned", StringComparison.Ordinal));
            Assert.Contains("3/3 scanned; 1 distinct credentials restored", messages[^1]);

            using (var coldIndex = new CollectorCheckpointIndex(root, message => throw new InvalidOperationException(message)))
            {
                await PennsylvaniaPalsBulkRosterProvider.RestoreSavedRowsAsync(root,
                    new Dictionary<string, PennsylvaniaPalsRow>(), new Dictionary<string, int>(),
                    new HashSet<string>(), now.AddDays(-7), CancellationToken.None,
                    new HashSet<string>(), (_, _, _) => { }, coldIndex);
                Assert.Equal(0, coldIndex.CacheHits);
            }

            await SavePartition(valid, now, [Individual("RS100009")]);
            File.SetLastWriteTimeUtc(PartitionPath(valid, ".json"), now.AddMinutes(1));
            File.Delete(PartitionPath(empty, ".json"));
            using var warmIndex = new CollectorCheckpointIndex(root, message => throw new InvalidOperationException(message));
            rows.Clear();
            restored.Clear();
            await PennsylvaniaPalsBulkRosterProvider.RestoreSavedRowsAsync(root, rows,
                new Dictionary<string, int>(), new HashSet<string>(), now.AddDays(-7),
                CancellationToken.None, restored, (_, _, _) => { }, warmIndex);
            Assert.Equal(1, warmIndex.CacheHits);
            Assert.Equal(valid, Assert.Single(restored));
            Assert.Equal("RS100009", Assert.Single(rows).Key);

            var oldFacility = "Facility:Branch Office:Adams:A";
            await SavePartition(oldFacility, now, [Facility("RO100001")], mode: PennsylvaniaPalsMode.Facility);
            rows.Clear();
            rows.Add("RO100002", Facility("RO100002"));
            restored.Clear();
            messages.Clear();
            await PennsylvaniaPalsBulkRosterProvider.RestoreSavedRowsAsync(root, rows,
                new Dictionary<string, int>(), new HashSet<string>(), now.AddDays(-7),
                CancellationToken.None, restored, (message, _, _) => messages.Add(message),
                onlyMode: PennsylvaniaPalsMode.Person);

            Assert.Equal(valid, Assert.Single(restored));
            Assert.Equal(new[] { "RO100002", "RS100009" }, rows.Keys.Order(StringComparer.Ordinal));
            Assert.Contains("1 distinct credentials restored", messages[^1]);
        }
        finally { Directory.Delete(root, recursive: true); }

        Task SavePartition(string partition, DateTime retrieved, PennsylvaniaPalsRow[] rows,
            string extension = ".json", PennsylvaniaPalsMode mode = PennsylvaniaPalsMode.Person)
        {
            return File.WriteAllTextAsync(PartitionPath(partition, extension), JsonSerializer.Serialize(new
            {
                Partition = partition, Mode = mode, ReportedTotal = rows.Length,
                RetrievedAtUtc = retrieved, Rows = rows
            }));
        }

        string PartitionPath(string partition, string extension) =>
            Path.Combine(root, Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(partition)))
                .ToLowerInvariant() + extension);
    }

    [Theory]
    [InlineData(PennsylvaniaPalsMode.Facility, false, true, false)]
    [InlineData(PennsylvaniaPalsMode.Facility, true, true, false)]
    [InlineData(PennsylvaniaPalsMode.Facility, true, false, true)]
    [InlineData(PennsylvaniaPalsMode.Person, true, false, false)]
    [InlineData(PennsylvaniaPalsMode.Person, false, true, true)]
    public void Scope_discovery_rejects_stale_or_mixed_license_types(
        PennsylvaniaPalsMode mode, bool hasBranches, bool hasSalespersons, bool accepted)
    {
        var options = new List<PennsylvaniaPalsOption>();
        if (hasBranches)
            options.Add(new("Branch Office", "number:391"));
        if (hasSalespersons)
            options.Add(new("Real Estate Salesperson-Standard", "number:405"));

        Assert.Equal(accepted, PennsylvaniaPalsCollectorSession.HasExpectedLicenseTypes(mode, options));
    }

    [Fact]
    public async Task Corrupt_checkpoint_index_reports_fallback_without_losing_original_data()
    {
        var root = Path.Combine(Path.GetTempPath(), "lms-checkpoint-index-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "checkpoint.json");
            await File.WriteAllTextAsync(path, """{"saved":true}""");
            await File.WriteAllTextAsync(Path.Combine(root, "checkpoint-index-v1.sqlite"), "not a database");
            var messages = new List<string>();
            using var index = new CollectorCheckpointIndex(root, messages.Add);
            var bytes = await index.ReadAsync(path, CancellationToken.None);
            Assert.Equal("""{"saved":true}""", System.Text.Encoding.UTF8.GetString(bytes));
            Assert.Contains("reading original checkpoint files", Assert.Single(messages));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Overlapping_partitions_enqueue_details_only_for_new_credentials()
    {
        using var detail = JsonDocument.Parse("""{"LicenseNumber":"RS100001"}""");
        var known = Individual("RS100001") with { Detail = detail.RootElement };
        var added = Individual("RS100002");
        var rows = new Dictionary<string, PennsylvaniaPalsRow>(StringComparer.OrdinalIgnoreCase)
        {
            [known.LicenseNumber] = known
        };
        var totals = new Dictionary<string, int> { [known.LicenceType] = 1 };

        var pending = PennsylvaniaPalsBulkRosterProvider.AddNewListings(
            [known with { LicenseNumber = "rs100001", Detail = null }, added, added], rows, totals);

        Assert.Equal(added, Assert.Single(pending));
        Assert.Equal(known, rows[known.LicenseNumber]);
        Assert.Equal(2, totals[known.LicenceType]);
    }

    [Fact]
    public void Pia_rotation_prefers_a_changed_ip_over_collector_region()
    {
        var options = new EgressIpOptions
        {
            PiaRegion = "auto"
        };

        Assert.Equal("auto",
            EgressIpRotator.ResolvePiaRegion(options, "Pennsylvania PALS access block"));
        Assert.Equal("auto",
            EgressIpRotator.ResolvePiaRegion(options, "New Jersey NJDOBI access block"));
    }

    [Fact]
    public void Pia_rotation_advances_through_us_regions()
    {
        string[] regions = ["us-atlanta", "us-brooklyn", "us-california"];

        Assert.Equal("us-brooklyn",
            EgressIpRotator.NextPiaRegion(regions, "us-atlanta"));
        Assert.Equal("us-atlanta",
            EgressIpRotator.NextPiaRegion(regions, "us-california"));
        Assert.Equal("us-atlanta",
            EgressIpRotator.NextPiaRegion(regions, "not-a-rotation-region"));
    }

    [Fact]
    public void Children_expand_one_more_alpha_prefix()
    {
        var children = PennsylvaniaPalsBulkRosterProvider.Children(
            new PennsylvaniaPalsPartition(PennsylvaniaPalsMode.Person, "Salesperson", "number:310",
                "Adams", "BA"));

        Assert.Equal(26, children.Count);
        Assert.Equal("BAA", children[0]);
        Assert.Equal("BAZ", children[25]);
        Assert.DoesNotContain(children, prefix => prefix.Any(char.IsDigit));
    }

    [Fact]
    public void Facility_children_include_numeric_prefixes()
    {
        var children = PennsylvaniaPalsBulkRosterProvider.Children(
            new PennsylvaniaPalsPartition(PennsylvaniaPalsMode.Facility, "Broker Company",
                "number:312", "Adams", ""));

        Assert.Equal(36, children.Count);
        Assert.Contains("0", children);
        Assert.Contains("9", children);
    }

    [Fact]
    public void Facility_search_rows_flagged_as_persons_by_pals_are_classified_as_facilities()
    {
        var row = new PennsylvaniaPalsRow(0, 1478634, 2569315, null, "", "", "", "", "FOX AND ROACH LP",
            "RO015565L", "Branch Office", "Active", null, null, "DOYLESTOWN", "Pennsylvania", "Bucks",
            "United States", "18901", "Real Estate Commission", "State Real Estate Commission", 99);

        Assert.Equal(1, PennsylvaniaPalsBulkRosterProvider.NormalizeSearchRow(row, PennsylvaniaPalsMode.Facility)?.IsFacility);
        Assert.Null(PennsylvaniaPalsBulkRosterProvider.NormalizeSearchRow(
            row with { FacilityName = "" }, PennsylvaniaPalsMode.Facility));
        Assert.Null(PennsylvaniaPalsBulkRosterProvider.NormalizeSearchRow(
            row with { LicenseNumber = " " }, PennsylvaniaPalsMode.Facility));
        Assert.Equal(0, PennsylvaniaPalsBulkRosterProvider.NormalizeSearchRow(
            row with { IsFacility = null }, PennsylvaniaPalsMode.Person)?.IsFacility);
        Assert.Null(PennsylvaniaPalsBulkRosterProvider.NormalizeSearchRow(
            row with { IsFacility = 1 }, PennsylvaniaPalsMode.Person));
    }

    [Fact]
    public void Search_pages_with_a_different_license_type_than_requested_are_rejected()
    {
        var row = new PennsylvaniaPalsRow(0, 1478634, 2569315, null, "", "", "", "", "FOX AND ROACH LP",
            "RO015565L", "Branch Office", "Active", null, null, "DOYLESTOWN", "Pennsylvania", "Bucks",
            "United States", "18901", "Real Estate Commission", "State Real Estate Commission", 99);

        Assert.Null(PennsylvaniaPalsBulkRosterProvider.FindMismatchedLicenseType(
            " branch office ", [row, row with { LicenceType = "BRANCH OFFICE" }]));
        var mismatch = row with { LicenseNumber = "RS123456", LicenceType = "Real Estate Salesperson-Standard" };
        Assert.Same(mismatch, PennsylvaniaPalsBulkRosterProvider.FindMismatchedLicenseType(
            "Branch Office", [row, mismatch]));
    }

    [Fact]
    public void Large_county_partitions_split_before_paging_all_rows()
    {
        var countyPartition = new PennsylvaniaPalsPartition(
            PennsylvaniaPalsMode.Person, "Salesperson", "number:310", "Bucks", "C");
        var statewidePartition = countyPartition with { County = "" };
        var deepestPartition = countyPartition with { Prefix = "CABC" };

        Assert.True(PennsylvaniaPalsBulkRosterProvider.ShouldSplitCountyPartition(countyPartition, 497));
        Assert.False(PennsylvaniaPalsBulkRosterProvider.ShouldSplitCountyPartition(countyPartition, 149));
        Assert.False(PennsylvaniaPalsBulkRosterProvider.ShouldSplitCountyPartition(statewidePartition, 497));
        Assert.False(PennsylvaniaPalsBulkRosterProvider.ShouldSplitCountyPartition(deepestPartition, 497));
    }

    [Fact]
    public void Saved_child_partition_implies_its_split_parents()
    {
        var ancestors = PennsylvaniaPalsBulkRosterProvider.SplitAncestors(
            "Person:Real Estate Salesperson-Standard:Chester:CA").ToArray();

        Assert.Equal(new[]
        {
            "Person:Real Estate Salesperson-Standard::",
            "Person:Real Estate Salesperson-Standard:Chester:",
            "Person:Real Estate Salesperson-Standard:Chester:C"
        }, ancestors);
        Assert.Empty(PennsylvaniaPalsBulkRosterProvider.SplitAncestors("Person:Broker-Standard::"));
    }

    [Fact]
    public void Commonwealth_maintenance_page_is_detected_as_unavailable()
    {
        Assert.True(ScrapingCollectorKit.IsSiteUnavailablePage(
            "The Commonwealth of Pennsylvania web site that you are trying to reach is either not available or\n\n"
            + "is undergoing maintenance. Please try back later.\n\nThank you for your patience."));
        Assert.False(ScrapingCollectorKit.IsSiteUnavailablePage("Pennsylvania Licensing System search"));
    }

    [Fact]
    public void Repeated_connection_closures_request_ip_rotation()
    {
        var closed = new Microsoft.Playwright.PlaywrightException(
            "net::ERR_CONNECTION_CLOSED at https://www.pals.pa.gov/#!/page/search");

        Assert.False(PennsylvaniaPalsCollectorSession.IsRepeatedConnectionRefusal(closed, 1));
        Assert.True(PennsylvaniaPalsCollectorSession.IsRepeatedConnectionRefusal(closed, 2));
        Assert.False(PennsylvaniaPalsCollectorSession.IsRepeatedConnectionRefusal(
            new TimeoutException("Timeout 30000ms exceeded."), 3));
        Assert.True(PennsylvaniaPalsCollectorSession.IsRepeatedConnectionRefusal(
            new HttpRequestException("Pennsylvania PALS returned HTTP -1: null"), 2));
        Assert.True(PennsylvaniaPalsCollectorSession.IsRepeatedConnectionRefusal(
            new Microsoft.Playwright.PlaywrightException("net::ERR_TOO_MANY_REDIRECTS at https://www.pals.pa.gov/"), 2));
    }

    [Fact]
    public void Adaptive_pacing_increases_on_failure_and_recovers_after_success()
    {
        Assert.Equal(1, PennsylvaniaPalsCollectorSession.NextPacingLevel(0, false));
        Assert.Equal(4, PennsylvaniaPalsCollectorSession.NextPacingLevel(4, false));
        Assert.Equal(1, PennsylvaniaPalsCollectorSession.NextPacingLevel(2, true));
        Assert.Equal(0, PennsylvaniaPalsCollectorSession.NextPacingLevel(0, true));
    }

    [Theory]
    [InlineData(false, 2, false, false)]
    [InlineData(false, 5, false, false)]
    [InlineData(true, 1, false, false)]
    [InlineData(true, 2, false, false)]
    [InlineData(false, 2, true, false)]
    [InlineData(false, 4, true, true)]
    public void Recovery_preserves_the_browser_unless_access_or_connection_is_blocked(
        bool accessBlock, int attempt, bool repeatedConnectionFailure, bool expected)
    {
        Assert.Equal(expected, PennsylvaniaPalsCollectorSession.ShouldResetSession(
            accessBlock, attempt, repeatedConnectionFailure));
        Assert.False(PennsylvaniaPalsCollectorSession.ShouldRotateEgress(
            false, 2, true));
        Assert.True(PennsylvaniaPalsCollectorSession.ShouldRotateEgress(
            false, 4, true));
        Assert.False(PennsylvaniaPalsCollectorSession.ShouldRotateEgress(
            true, 2, false));
        Assert.False(PennsylvaniaPalsCollectorSession.ShouldRotateEgress(
            true, 5, true));
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.Forbidden)]
    [InlineData(System.Net.HttpStatusCode.TooManyRequests)]
    public void Access_blocks_stop_the_run_without_rotation_and_preserve_a_retry_time(
        System.Net.HttpStatusCode status)
    {
        var sourceError = new PennsylvaniaPalsAccessException("PALS access block.",
            true, status);

        var pause = PennsylvaniaPalsCollectorSession.PauseForAccessBlock(sourceError);

        Assert.Equal(status, pause.StatusCode);
        Assert.True(pause.StopRetryingCurrentRun);
        Assert.InRange(pause.RetryAfterUtc!.Value,
            DateTimeOffset.UtcNow.AddMinutes(14),
            DateTimeOffset.UtcNow.AddMinutes(16));
        Assert.Contains("without automatic IP rotation", pause.Message);
        Assert.Contains("checkpoints are retained", pause.Message);
    }

    [Theory]
    [InlineData("", 60, true)]
    [InlineData("Loading...", 75, true)]
    [InlineData("Loading...", 45, false)]
    [InlineData("Performing security verification", 120, false)]
    [InlineData("BPOA Pennsylvania Licensing System", 120, true)]
    public void Blank_pals_page_reloads_but_verification_waits(
        string body, int waitSeconds, bool expected) =>
        Assert.Equal(expected,
            PennsylvaniaPalsCollectorSession.ShouldReloadSearchPage(body, waitSeconds));

    [Fact]
    public void ReadCapture_rejects_duplicate_credential_ids()
    {
        var capture = new PennsylvaniaPalsCapture(
            PennsylvaniaPalsBulkImportService.State,
            PennsylvaniaPalsBulkImportService.ParserVersion,
            PennsylvaniaPalsBulkImportService.SourceUrl,
            DateTime.UtcNow.ToString("O"),
            [Individual("RS123456")],
            [Facility("RS123456")],
            new()
            {
                [PennsylvaniaPalsBulkImportService.IndividualsTotalKey] = 1,
                [PennsylvaniaPalsBulkImportService.FacilitiesTotalKey] = 1
            },
            []);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(capture));
            Assert.Throws<InvalidDataException>(() => PennsylvaniaPalsBulkImportService.ReadCapture(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Import_maps_facility_profile_details_and_employment_links()
    {
        var root = Path.Combine(Path.GetTempPath(), "lms-pa-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var personDetail = JsonDocument.Parse("""
                {"LicenseNumber":"AB100001","IssueDate":"6/29/2023","ExpiryDate":"5/31/2028",
                 "PrerequisiteInformation":[
                   {"LicenseNumber":"RB200001","Relationship":"Employment","AssociationDate":"7/1/2023"},
                   {"LicenseNumber":"RB999999","Relationship":"Employment","AssociationDate":"1/1/2020"}]}
                """);
            using var facilityDetail = JsonDocument.Parse("""
                {"LicenseNumber":"RB200001","IssueDate":"1/15/2010","ExpiryDate":"5/31/2028",
                 "AddressLine1":"1 MARKET ST","AddressLine4":"HARRISBURG, PA 17101",
                 "PrerequisiteInformation":[
                   {"LicenseNumber":"AB100001","Relationship":"Employment","AssociationDate":"6/30/2023"}]}
                """);
            var person = Individual("AB100001") with { Detail = personDetail.RootElement.Clone() };
            var facility = Facility("RB200001") with
            {
                City = null, State = null, Zipcode = null, Detail = facilityDetail.RootElement.Clone()
            };
            var capture = new PennsylvaniaPalsCapture(
                PennsylvaniaPalsBulkImportService.State, PennsylvaniaPalsBulkImportService.ParserVersion,
                PennsylvaniaPalsBulkImportService.SourceUrl, DateTime.UtcNow.ToString("O"),
                [person], [facility],
                new()
                {
                    [PennsylvaniaPalsBulkImportService.IndividualsTotalKey] = 1,
                    [PennsylvaniaPalsBulkImportService.FacilitiesTotalKey] = 1
                }, []);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(capture);
            await File.WriteAllBytesAsync(Path.Combine(root, PennsylvaniaPalsBulkImportService.CaptureFileName), bytes);
            await File.WriteAllTextAsync(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(new[]
            {
                new FloridaBulkManifestEntry(PennsylvaniaPalsBulkImportService.CaptureFileName, 2, bytes.Length,
                    Convert.ToHexString(SHA256.HashData(bytes)), PennsylvaniaPalsBulkImportService.SourceUrl,
                    DateTimeOffset.UtcNow, "test", new())
            }));
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync();
            await db.Database.EnsureCreatedAsync();

            var importedId = await new PennsylvaniaPalsBulkImportService(db).ImportArchiveAsync(root);

            Assert.Equal(new Guid(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { capture.Individuals, capture.Facilities })).AsSpan(0, 16)), importedId);
            var licensee = await db.RegulatoryLicensees.SingleAsync();
            Assert.Equal(new DateOnly(2023, 6, 29), licensee.LicenseIssuedDate);
            Assert.Equal(new DateOnly(2028, 5, 31), licensee.LicenseRenewalDate);
            var firm = await db.RegulatoryFirms.SingleAsync();
            Assert.Equal("1 MARKET ST, HARRISBURG, PA 17101", firm.Address);
            Assert.Equal(new DateOnly(2010, 1, 15), firm.LicenseIssuedDate);
            var affiliation = await db.RegulatoryFirmLicenseeAffiliations.SingleAsync();
            Assert.Equal((firm.Id, licensee.Id), (affiliation.FirmId, affiliation.LicenseeId));
            Assert.Equal(new DateOnly(2023, 6, 30), affiliation.RelationshipEffectiveDate);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Import_saves_in_batches_and_links_records_across_batch_boundaries()
    {
        var root = Path.Combine(Path.GetTempPath(), "lms-pa-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var individuals = Enumerable.Range(1, 300).Select(n => Individual($"AB{n:D6}")).ToArray();
            individuals[0] = individuals[0] with { Status = "" };
            using var facilityDetail = JsonDocument.Parse("""
                {"LicenseNumber":"RB200001","PrerequisiteInformation":[
                  {"LicenseNumber":"AB000300","Relationship":"Employment","AssociationDate":"7/1/2023"}]}
                """);
            var facility = Facility("RB200001") with { Detail = facilityDetail.RootElement.Clone() };
            var capture = new PennsylvaniaPalsCapture(
                PennsylvaniaPalsBulkImportService.State, PennsylvaniaPalsBulkImportService.ParserVersion,
                PennsylvaniaPalsBulkImportService.SourceUrl, DateTime.UtcNow.ToString("O"),
                individuals, [facility],
                new()
                {
                    [PennsylvaniaPalsBulkImportService.IndividualsTotalKey] = individuals.Length,
                    [PennsylvaniaPalsBulkImportService.FacilitiesTotalKey] = 1
                }, []);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(capture);
            await File.WriteAllBytesAsync(Path.Combine(root, PennsylvaniaPalsBulkImportService.CaptureFileName), bytes);
            await File.WriteAllTextAsync(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(new[]
            {
                new FloridaBulkManifestEntry(PennsylvaniaPalsBulkImportService.CaptureFileName, 301, bytes.Length,
                    Convert.ToHexString(SHA256.HashData(bytes)), PennsylvaniaPalsBulkImportService.SourceUrl,
                    DateTimeOffset.UtcNow, "test", new())
            }));
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync();
            await db.Database.EnsureCreatedAsync();
            var staged = new List<long>();

            await new PennsylvaniaPalsBulkImportService(db).ImportArchiveAsync(root, staged: staged.Add);

            Assert.Equal(300, await db.RegulatoryLicensees.CountAsync());
            Assert.Equal(301, await db.RegulatorySourceRecords.CountAsync());
            Assert.Equal(301, await db.RegulatorySourceRecords.MaxAsync(row => row.SourceRowNumber));
            Assert.Equal([250L, 301L], staged);
            var affiliation = await db.RegulatoryFirmLicenseeAffiliations.SingleAsync();
            var linked = await db.RegulatoryLicensees.SingleAsync(row => row.Id == affiliation.LicenseeId);
            Assert.Equal("AB000300", linked.LicenseNumber);
            Assert.Equal("Unknown", (await db.RegulatoryLicensees.SingleAsync(row => row.LicenseNumber == "AB000001")).LicenseStatus);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DetailEvidenceMustContainTheExactListingIdentity()
    {
        var row = Individual("RS123456");
        using var matching = System.Text.Json.JsonDocument.Parse(
            """{"LicenseNumber":"RS123456","StatusEffectiveDate":"2026-01-01"}""");
        using var conflicting = System.Text.Json.JsonDocument.Parse(
            """{"LicenseNumber":"RS654321","StatusEffectiveDate":"2026-01-01"}""");

        Assert.True(PennsylvaniaPalsBulkRosterProvider.IsUsableDetail(
            matching.RootElement, row));
        Assert.False(PennsylvaniaPalsBulkRosterProvider.IsUsableDetail(
            conflicting.RootElement, row));
    }

    [Fact]
    public void CombinedFingerprintChangesWhenOnlyTheDetailChanges()
    {
        using var firstDetail = System.Text.Json.JsonDocument.Parse(
            """{"LicenseNumber":"RS123456","ExpirationDate":"2027-01-01"}""");
        using var secondDetail = System.Text.Json.JsonDocument.Parse(
            """{"LicenseNumber":"RS123456","ExpirationDate":"2028-01-01"}""");
        var row = Individual("RS123456");

        var first = ScrapingCollectorKit.ListingFingerprint(
            row with { Detail = firstDetail.RootElement.Clone() });
        var second = ScrapingCollectorKit.ListingFingerprint(
            row with { Detail = secondDetail.RootElement.Clone() });

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void DetailRejectionReasonsDistinguishEmptyFieldlessAndMismatchedProfiles()
    {
        var row = Individual("RS123456");
        using var empty = System.Text.Json.JsonDocument.Parse("null");
        using var fieldless = System.Text.Json.JsonDocument.Parse("{}");
        using var text = System.Text.Json.JsonDocument.Parse("\"RS123456\"");
        using var mismatched = System.Text.Json.JsonDocument.Parse("""{"LicenseNumber":"RS654321"}""");

        var reasons = new[] { empty, fieldless, text, mismatched }
            .Select(document => PennsylvaniaPalsBulkRosterProvider.DetailRejectionReason(document.RootElement, row))
            .ToArray();

        Assert.All(reasons, Assert.NotNull);
        Assert.Equal(reasons.Length, reasons.Distinct().Count());
        Assert.DoesNotContain(reasons, reason => reason!.Contains("RS123456"));
    }

    [Fact]
    public void ActiveCampaignKeepsListingCheckpointsBackToItsBaseline()
    {
        var started = new DateTimeOffset(2026, 12, 8, 1, 0, 0, TimeSpan.Zero);
        var seeded = new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal(started.AddDays(-7), PennsylvaniaPalsBulkRosterProvider.ListingCutoffUtc(new(started)));
        Assert.Equal(seeded, PennsylvaniaPalsBulkRosterProvider.ListingCutoffUtc(new(started, seeded)));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(5, true)]
    public void Repeated_null_search_responses_reload_a_fresh_form(int failedAttempt, bool expected) =>
        Assert.Equal(expected, PennsylvaniaPalsCollectorSession.ShouldReloadFormAfterNullResponse(failedAttempt));

    [Fact]
    public void Rotation_probe_reports_only_the_first_response_after_rotation()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
        var probe = new RotationResponseProbe(clock);

        Assert.Null(probe.Complete("accepted"));
        probe.Start();
        clock.Advance(TimeSpan.FromSeconds(42));

        Assert.Equal("first response after IP rotation blocked again (HTTP 403) in 42s",
            probe.Complete("blocked again (HTTP 403)"));
        Assert.Null(probe.Complete("accepted"));
    }

    [Fact]
    public async Task End_of_run_pass_retries_only_details_deferred_in_this_campaign()
    {
        var root = Path.Combine(Path.GetTempPath(), "lms-pa-detail-retry-" + Guid.NewGuid().ToString("N"));
        var options = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var verified = Individual("RS100001");
        var deferred = Individual("RS100002");
        try
        {
            using var verifiedDetail = System.Text.Json.JsonDocument.Parse("""{"LicenseNumber":"RS100001"}""");
            await SaveDetailAsync(verified, verifiedDetail.RootElement.Clone(), null);
            await SaveDetailAsync(deferred, null, "Pennsylvania PALS detail response was empty.");
            var rows = new Dictionary<string, PennsylvaniaPalsRow>(StringComparer.OrdinalIgnoreCase)
            {
                [verified.LicenseNumber] = verified,
                [deferred.LicenseNumber] = deferred
            };
            var campaignStarted = DateTimeOffset.UtcNow.AddMinutes(-5);
            var requested = new List<string>();
            var progress = new List<string>();
            var deferredDetails = new HashSet<string>();

            var firstPass = await PennsylvaniaPalsBulkRosterProvider.CollectDetailsAsync(
                (_, _) => throw new InvalidOperationException("Saved campaign details must not be refetched."),
                root, rows, rows.Values.ToArray(), campaignStarted, [], (message, _, _) => progress.Add(message),
                CancellationToken.None, deferredDetails: deferredDetails);
            Assert.Equal(deferred.LicenseNumber, Assert.Single(deferredDetails));
            var retryPass = await PennsylvaniaPalsBulkRosterProvider.CollectDetailsAsync(
                (row, _) =>
                {
                    requested.Add(row.LicenseNumber);
                    using var detail = System.Text.Json.JsonDocument.Parse(
                        $$"""{"LicenseNumber":"{{row.LicenseNumber}}"}""");
                    return Task.FromResult(detail.RootElement.Clone());
                },
                root, rows, deferredDetails.Select(number => rows[number]), campaignStarted, [],
                (_, _, _) => { }, CancellationToken.None, (firstPass.Verified, 0), retryDeferred: true,
                deferredDetails: deferredDetails);

            Assert.Equal((1, 1), firstPass);
            Assert.Contains("0/2 scanned", progress[0]);
            Assert.Contains("2/2 scanned; 2 reused, 0 fetched live", progress[^1]);
            Assert.Equal((2, 0), retryPass);
            Assert.Empty(deferredDetails);
            Assert.Equal([deferred.LicenseNumber], requested);
            Assert.NotNull(rows[deferred.LicenseNumber].Detail);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        Task SaveDetailAsync(PennsylvaniaPalsRow row, System.Text.Json.JsonElement? content, string? error) =>
            ScrapingCollectorKit.SaveDetailCheckpointAsync(
                ScrapingCollectorKit.CheckpointPath(Path.Combine(root, "details"), "individuals", row.LicenseNumber),
                new PennsylvaniaPalsDetailEvidence(row.LicenseNumber, content, error),
                ScrapingCollectorKit.ListingFingerprint(row with { Detail = null }, options),
                CancellationToken.None, options);
    }

    [Fact]
    public void Consecutive_server_errors_on_different_licenses_request_a_fresh_session()
    {
        var streak = new PennsylvaniaServerErrorStreak();

        Assert.False(streak.RecordFailure("RS1"));
        Assert.False(streak.RecordFailure("RS1"));
        streak.RecordSuccess();
        Assert.False(streak.RecordFailure("RS2"));
        Assert.True(streak.RecordFailure("RS3"));
        Assert.False(streak.RecordFailure("RS4"));
    }

    [Fact]
    public async Task Server_error_defers_only_that_license_without_outer_retries()
    {
        var root = Path.Combine(Path.GetTempPath(), "lms-pa-detail-500-" + Guid.NewGuid().ToString("N"));
        var failing = Individual("RS100001");
        var healthy = Individual("RS100002");
        try
        {
            var rows = new Dictionary<string, PennsylvaniaPalsRow>(StringComparer.OrdinalIgnoreCase)
            {
                [failing.LicenseNumber] = failing,
                [healthy.LicenseNumber] = healthy
            };
            var requested = new List<string>();

            var counts = await PennsylvaniaPalsBulkRosterProvider.CollectDetailsAsync(
                (row, _) =>
                {
                    requested.Add(row.LicenseNumber);
                    if (row.LicenseNumber == failing.LicenseNumber)
                        throw new PennsylvaniaDetailServerErrorException("HTTP 500");
                    using var detail = System.Text.Json.JsonDocument.Parse(
                        $$"""{"LicenseNumber":"{{row.LicenseNumber}}"}""");
                    return Task.FromResult(detail.RootElement.Clone());
                },
                root, rows, rows.Values.ToArray(), DateTimeOffset.UtcNow.AddMinutes(-5), [],
                (_, _, _) => { }, CancellationToken.None);

            Assert.Equal((1, 1), counts);
            Assert.Equal([failing.LicenseNumber, healthy.LicenseNumber], requested);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public void Advance(TimeSpan by) => current += by;
        public override DateTimeOffset GetUtcNow() => current;
    }

    private static PennsylvaniaPalsRow Individual(string licenseNumber) =>
        new(0, 1, 1, "ALEX PERSON", "ALEX", null, "PERSON", null, null,
            licenseNumber, "Real Estate Salesperson-Standard", "Active", null, null,
            "Harrisburg", "Pennsylvania", "Dauphin", "United States", "17101",
            "Real Estate Commission", "State Real Estate Commission", 1);

    private static PennsylvaniaPalsRow Facility(string licenseNumber) =>
        Individual(licenseNumber) with
        {
            IsFacility = 1,
            FullName = "EXAMPLE REALTY",
            FacilityName = "EXAMPLE REALTY",
            LicenceType = "Broker (Corp LLC Partner)-Standard"
        };
}
