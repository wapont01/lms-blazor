using System.Text.Json;
using Lms.Application.Services;
using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class OklahomaCollectorTests
{
    [Fact]
    public async Task Cached_listing_page_still_requires_matching_total_and_freshness()
    {
        var root = Path.Combine(Path.GetTempPath(), $"oklahoma-page-index-{Guid.NewGuid():N}");
        try
        {
            const string category = "registrants";
            await ScrapingCollectorKit.SaveListingPageAsync(root, category, 50, 51, new[] { "last record" },
                CancellationToken.None);
            using (var cold = OpenIndex())
                Assert.NotNull(await ReadPageAsync(cold, 51, TimeSpan.FromDays(1)));
            using var warm = OpenIndex();

            var current = await ReadPageAsync(warm, 51, TimeSpan.FromDays(1));
            Assert.NotNull(current);
            Assert.Equal("last record", Assert.Single(current.Rows));
            Assert.Null(await ReadPageAsync(warm, 52, TimeSpan.FromDays(1)));
            Assert.Null(await ReadPageAsync(warm, 51, TimeSpan.Zero));
            Assert.Equal(3, warm.CacheHits);

            CollectorCheckpointIndex OpenIndex() =>
                new(root, message => throw new InvalidOperationException(message));
            Task<ListingPageCheckpoint<string>?> ReadPageAsync(
                CollectorCheckpointIndex index, int total, TimeSpan freshness) =>
                ScrapingCollectorKit.LoadListingPageAsync<string>(
                    root, category, 50, total, freshness, CancellationToken.None, null, index);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task NumericRegistrationNumberSurvivesDetailCheckpoint()
    {
        const string json = """
            {"id":"1","firstName":"Test","lastName":"Licensee","licenseNumber":"001234","licenseCategory":"Sales Associate",
             "licenseStatus":"Active","placesOfPractice":[],
             "registrationRecords":[{"licenseNumber":134330,"sourceDetail":"preserved"}],
             "registrationHistory":[]}
            """;
        var record = JsonSerializer.Deserialize<OklahomaRegistrant>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var path = Path.Combine(Path.GetTempPath(), $"oklahoma-detail-{Guid.NewGuid():N}.json");
        try
        {
            await ScrapingCollectorKit.SaveJsonAsync(path, record, CancellationToken.None);
            var restored = await ScrapingCollectorKit.LoadJsonAsync<OklahomaRegistrant>(path, CancellationToken.None);

            Assert.NotNull(restored);
            Assert.True(OklahomaOrecBulkRosterProvider.IsUsableDetail(restored));
            Assert.Equal(134330, restored.RegistrationRecords[0].GetProperty("licenseNumber").GetInt32());
            Assert.Equal("preserved", restored.RegistrationRecords[0].GetProperty("sourceDetail").GetString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task InvalidDetailJsonIsDeferredInsteadOfStoppingCollection()
    {
        var messages = new List<string>();
        var result = await ScrapingCollectorKit.RetryOrDeferAsync(
            "Oklahoma", "registrant 1",
            () => Task.FromException<string>(new JsonException("Invalid detail")),
            error => $"deferred: {error}", messages.Add, CancellationToken.None, attempts: 1);

        Assert.Equal("deferred: Invalid detail", result);
        Assert.Contains(messages, message => message.Contains("deferred and continuing"));
    }

    [Fact]
    public async Task DetailCheckpointReusesOnlyTheMatchingListing()
    {
        var root = Path.Combine(Path.GetTempPath(), $"oklahoma-listing-{Guid.NewGuid():N}");
        var path = Path.Combine(root, "registrant", "1.json");
        try
        {
            var originalListing = JsonSerializer.Deserialize<JsonElement>(
                """{"id":"1","licenseNumber":"123","status":"Active"}""");
            var originalDetail = JsonSerializer.Deserialize<OklahomaRegistrant>("""
                {"id":"1","licenseNumber":"123","licenseCategory":"Broker","licenseStatus":"Active",
                 "placesOfPractice":[],"registrationRecords":[],"registrationHistory":[]}
                """,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            var fingerprint = ScrapingCollectorKit.ListingFingerprint(originalListing);
            await ScrapingCollectorKit.SaveDetailCheckpointAsync(
                path, originalDetail, fingerprint, CancellationToken.None);

            var loaded = await ScrapingCollectorKit.LoadDetailCheckpointAsync<OklahomaRegistrant>(
                path, CancellationToken.None);
            var unchanged = JsonSerializer.Deserialize<JsonElement>(
                """{"id":"1","licenseNumber":"123","status":"Active"}""");
            var changed = JsonSerializer.Deserialize<JsonElement>(
                """{"id":"1","licenseNumber":"123","status":"Inactive"}""");

            Assert.NotNull(loaded);
            Assert.Equal(
                ScrapingCollectorKit.CombinedFingerprint(fingerprint, originalDetail),
                loaded.CombinedFingerprint);
            Assert.Equal(fingerprint, ScrapingCollectorKit.ListingFingerprint(unchanged));
            Assert.NotEqual(fingerprint, ScrapingCollectorKit.ListingFingerprint(changed));
            Assert.Equal(originalDetail.Id, loaded.Detail.Id);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LegacyDetailCheckpointForcesOneRefreshWithoutLosingTheDetail()
    {
        var root = Path.Combine(Path.GetTempPath(), $"oklahoma-legacy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "1.json");
        try
        {
            var detail = JsonSerializer.Deserialize<OklahomaRegistrant>("""
                {"id":"1","licenseNumber":"123","licenseCategory":"Broker","licenseStatus":"Active",
                 "placesOfPractice":[],"registrationRecords":[],"registrationHistory":[]}
                """,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            await ScrapingCollectorKit.SaveJsonAsync(path, detail, CancellationToken.None);

            var loaded = await ScrapingCollectorKit.LoadDetailCheckpointAsync<OklahomaRegistrant>(
                path, CancellationToken.None);

            Assert.NotNull(loaded);
            Assert.Null(loaded.CombinedFingerprint);
            Assert.Equal(detail.Id, loaded.Detail.Id);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ListingDeltaClassifiesNewChangedUnchangedAndRemoved()
    {
        var captured = DateTimeOffset.UtcNow;
        var fingerprint = ScrapingCollectorKit.ListingFingerprint(new { Status = "Active" });

        Assert.Equal(ListingDeltaDisposition.New,
            ScrapingCollectorKit.ClassifyListingCheckpoint(false, false, null, fingerprint, null,
                TimeSpan.FromHours(24)));
        Assert.Equal(ListingDeltaDisposition.Changed,
            ScrapingCollectorKit.ClassifyListingCheckpoint(true, true, "OLD", fingerprint, captured,
                TimeSpan.FromHours(24)));
        Assert.Equal(ListingDeltaDisposition.Changed,
            ScrapingCollectorKit.ClassifyListingCheckpoint(true, true, fingerprint, fingerprint,
                captured.AddHours(-25), TimeSpan.FromHours(24)));
        Assert.Equal(ListingDeltaDisposition.Unchanged,
            ScrapingCollectorKit.ClassifyListingCheckpoint(true, true, fingerprint, fingerprint,
                captured, TimeSpan.FromHours(24)));

        var root = Path.Combine(Path.GetTempPath(), $"oklahoma-removals-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "registrant"));
        try
        {
            File.WriteAllText(ScrapingCollectorKit.CheckpointPath(root, "registrant", "1"), "{}");
            File.WriteAllText(ScrapingCollectorKit.CheckpointPath(root, "registrant", "2"), "{}");
            Assert.Single(ScrapingCollectorKit.ObsoleteDetailCheckpoints(root, "registrant", ["1"]));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ListingIndexComparisonReportsTheCompleteDelta()
    {
        var previous = new Dictionary<string, string>
        {
            ["unchanged"] = "A",
            ["changed"] = "B",
            ["removed"] = "C"
        };
        var current = new Dictionary<string, string>
        {
            ["unchanged"] = "A",
            ["changed"] = "NEW",
            ["added"] = "D"
        };

        var delta = ScrapingCollectorKit.CompareListingIndexes(previous, current);

        Assert.Equal(1, delta.Added);
        Assert.Equal(1, delta.Changed);
        Assert.Equal(1, delta.Unchanged);
        Assert.Equal(1, delta.Removed);
    }

    [Fact]
    public void RegistryBodyUnwrapsStringEncodedObjectAndRejectsPlainText()
    {
        var body = OklahomaOrecBulkRosterProvider.ParseRegistryBody(
            JsonSerializer.Serialize("""{"id":"1","licenseNumber":"123"}"""));

        Assert.Equal("1", body.GetProperty("id").GetString());
        var error = Assert.Throws<InvalidDataException>(() =>
            OklahomaOrecBulkRosterProvider.ParseRegistryBody("\"temporary upstream message\""));
        Assert.Contains("unexpected text response", error.Message);
    }

    [Theory]
    [InlineData("Public Registry", null)]
    [InlineData(
        "Performing security verification. Please wait.",
        "Oklahoma security verification is visible; complete it in the collector browser")]
    [InlineData(
        "Loading registry",
        "Oklahoma collector browser is loading the registry; no human verification is visible")]
    public void RegistryReadinessReportsVisibleVerification(
        string body, string? expected) =>
        Assert.Equal(expected, OklahomaOrecBulkRosterProvider.RegistryReadinessMessage(body));

    [Fact]
    public void NamelessRegistrantIsNotAUsableDetail()
    {
        var registrant = JsonSerializer.Deserialize<OklahomaRegistrant>("""
            {"id":"1","licenseNumber":"T8888","licenseCategory":"Sales Associate",
             "licenseStatus":"Active","placesOfPractice":[],"registrationRecords":[],
             "registrationHistory":[]}
            """, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        Assert.False(OklahomaOrecBulkRosterProvider.IsUsableDetail(registrant));
    }

    [Fact]
    public void RegistrantCanUseRegistrationLicenseNumberWhenTopLevelNumberIsBlank()
    {
        var registrant = JsonSerializer.Deserialize<OklahomaRegistrant>("""
            {"id":"1","firstName":"Nicholas","lastName":"Holley","licenseNumber":"",
             "licenseCategory":"Provisional Sales Associate","licenseStatus":"Inactive",
             "placesOfPractice":[],"registrationRecords":[{"licenseNumber":200098}],
             "registrationHistory":[]}
            """, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        Assert.True(OklahomaOrecBulkRosterProvider.IsUsableDetail(registrant));
    }

    [Fact]
    public void FacilityProgressUsesCumulativeExpectedTotal()
    {
        const long registrants = 88_089;
        const long facilityDetails = 166;
        const long facilities = 8_686;

        var progress = OklahomaOrecBulkRosterProvider.CumulativeProgress(
            registrants, facilityDetails, facilities);

        Assert.Equal(88_255, progress.Rows);
        Assert.Equal(96_775, progress.ExpectedRows);
    }
}
