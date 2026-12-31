using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class CollectionControlCenterTests
{
    [Fact]
    public void EveryRosterStateExplainsHowItsFirmsAreCreated()
    {
        string[] jurisdictions =
        [
            "Alabama", "Alaska", "Arizona", "Arkansas", "California", "Colorado", "Connecticut", "Delaware",
            "District of Columbia", "Florida", "Georgia", "Hawaii", "Idaho", "Illinois", "Indiana", "Iowa", "Kansas",
            "Kentucky", "Louisiana", "Maine", "Maryland", "Massachusetts", "Michigan", "Minnesota", "Mississippi",
            "Missouri", "Montana", "Nebraska", "Nevada", "New Hampshire", "New Jersey", "New Mexico", "New York",
            "North Carolina", "North Dakota", "Ohio", "Oklahoma", "Oregon", "Pennsylvania", "Puerto Rico",
            "Rhode Island", "South Carolina", "South Dakota", "Tennessee", "Texas", "Utah", "Vermont", "Virginia",
            "Washington", "West Virginia", "Wisconsin", "Wyoming"
        ];

        Assert.All(jurisdictions, state => Assert.True(Lms.Application.Services.RegulatoryRoster.HasBulkProvider(state), state));
        Assert.Empty(jurisdictions.Where(state => BulkRosterFirmCoverage.For(state) is not { Captured.Length: > 0 }));
    }

    [Fact]
    public void RunDiagnosticsKeepReportedErrorsSeparateFromRecoveryActions()
    {
        const string fetchError = "Pennsylvania PALS detail recovery: TypeError: Failed to fetch (2/6)";
        var diagnostics = CollectionRunDiagnostics.Empty
            .Observe(null, fetchError)
            .Observe(fetchError, fetchError)
            .Observe(fetchError, "Pennsylvania PALS host egress IP changed; reopening the collector browser")
            .Observe(null, "Pennsylvania PALS detail HTTP 500 for RS1; retrying the same request once")
            .Observe(null, "Pennsylvania PALS detail recovery: 5 HTTP 500 responses within 10 minutes; cooling down")
            .Observe(null, "Pennsylvania PALS detail recovery: the cooldown check succeeded; resuming details.")
            .Observe(null, "New Jersey access is blocked; stopping browser work and rotating host egress IP before resuming the checkpoint.")
            .Observe(null, "Minnesota Sircon: Retrying on a fresh form with 10 rows/page.")
            .Observe(null, "Minnesota Sircon: redirect-loop recovery step failed: retry budget exhausted.")
            .Observe(null, "Minnesota Sircon egress failover skipped (cooldown or not configured)")
            .Observe(null, "Pennsylvania PALS verification is visible")
            .Observe("Pennsylvania PALS verification is visible", "Pennsylvania PALS waiting for verification")
            .Observe(null, "Pennsylvania PALS details: 99 scanned; 28 deferred");

        Assert.Equal(3, diagnostics.Errors.Count);
        Assert.Equal(1, diagnostics.Errors["Network / fetch"]);
        Assert.Equal(1, diagnostics.Errors["HTTP 500"]);
        Assert.Equal(1, diagnostics.Errors["Other reported error"]);
        Assert.Equal(7, diagnostics.Recoveries.Count);
        Assert.Equal(1, diagnostics.Recoveries["Resume from saved progress"]);
        Assert.Equal(2, diagnostics.Recoveries["Request retry"]);
        Assert.Equal(2, diagnostics.Recoveries["Egress rotation"]);
        Assert.Equal(1, diagnostics.Recoveries["Browser / session reset"]);
        Assert.Equal(1, diagnostics.Recoveries["Cooldown / backoff"]);
        Assert.Equal(1, diagnostics.Recoveries["Verification wait"]);
        Assert.Equal(1, diagnostics.Recoveries["Recovery failure"]);
    }

    [Fact]
    public void LouisianaRotationsSeparatePlannedFromRefusalAndCountdownsAreNotRepeated()
    {
        var diagnostics = CollectionRunDiagnostics.Empty
            .Observe(null, "Louisiana: request budget of 28 reached; rotating the public IP (rotation 1)")
            .Observe(null, "Louisiana: LREC refused the request (HTTP 400); rotating the public IP (rotation 2)")
            .Observe(null, "Louisiana: LREC refused the request (HTTP 400) from 5 addresses in a row; cooling down for 20 min (until about 20:15). Saved progress is kept")
            .Observe(null, "Louisiana: waiting for LREC to accept requests again; continues in 19 min (about 20:15). Saved progress is kept");

        Assert.Equal(2, diagnostics.Errors["HTTP 400"]);
        Assert.Equal(1, diagnostics.Recoveries["Planned IP rotation"]);
        Assert.Equal(1, diagnostics.Recoveries["Egress rotation"]);
        Assert.Equal(1, diagnostics.Recoveries["Cooldown / backoff"]);
        Assert.Equal("Cooldown / backoff: 1 · Egress rotation: 1 · Planned IP rotation: 1",
            CollectionRunDiagnostics.Format(diagnostics.Recoveries));
    }

    [Fact]
    public void ResumeMessagesCountedAsRecoveriesAppearInTheBreakdown()
    {
        var diagnostics = CollectionRunDiagnostics.Empty
            .Observe(null, "Resuming Louisiana campaign; saved searches and profiles are reused");

        Assert.Empty(diagnostics.Errors);
        Assert.Equal(1, diagnostics.Recoveries["Resume from saved progress"]);
    }

    [Theory]
    [InlineData("Pennsylvania details: 122,943 scanned; 57,550 fetched; 65,393 reused; 122,915 verified, 28 deferred", 2532, 28)]
    [InlineData("Retry pass for 1,234 deferred details", 2532, 1234)]
    [InlineData("Tennessee detail 123456 deferred for administrator verification", 7, 7)]
    [InlineData("Detail fetch continuing; no summary yet", 7, 7)]
    public void DeferredCountUsesExplicitTotalsAndIgnoresDeferredProgressText(
        string progress, int current, int expected) =>
        Assert.Equal(expected, BulkCollectionService.DeferredCount(current, null, progress));

    [Fact]
    public void CampaignHistoryPreservesTerminalErrorBreakdownAndDistinguishesOlderRuns()
    {
        var now = DateTime.UtcNow;
        var diagnostics = CollectionRunDiagnostics.Empty.RecordFailure(
            new HttpRequestException("Source denied the request", null, System.Net.HttpStatusCode.Forbidden), null);
        var older = new CollectionControlCenterHistory("Pennsylvania", "Completed", now, now, 0, 0, 0, null, null);
        var current = older with { Outcome = "Failed", Diagnostics = diagnostics };
        var history = System.Text.Json.JsonSerializer.Deserialize<CollectionControlCenterHistory[]>(
            System.Text.Json.JsonSerializer.Serialize(new[] { older, current }));

        Assert.NotNull(history);
        Assert.Null(history[0].Diagnostics);
        Assert.NotNull(history[1].Diagnostics);
        Assert.Equal(1, history[1].Diagnostics!.Errors["HTTP 403"]);
        Assert.Empty(history[1].Diagnostics!.Recoveries);
    }

    [Fact]
    public void ProgressMetricsCalculateRatePercentAndEta()
    {
        var started = DateTime.UtcNow.AddHours(-2);
        var status = new FloridaBulkCollectionStatus(
            "Downloading", null, started, null, null, null,
            [new("capture.json", "detail 1,000/5,000", 1000, 0) { ExpectedRows = 5000 }]);

        var metrics = CollectionControlCenterService.CalculateProgress(
            status, 500, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow);

        Assert.Equal(1000, metrics.CurrentRows);
        Assert.Equal(5000, metrics.ExpectedRows);
        Assert.Equal(20, metrics.Percent);
        Assert.InRange(metrics.RecordsPerHour!.Value, 499.9, 500.1);
        Assert.NotNull(metrics.EstimatedRemaining);
        Assert.InRange(metrics.EstimatedRemaining.Value.TotalHours, 7.9, 8.1);
    }

    [Fact]
    public void ProgressMetricsDoNotCreateNegativeEtaForCompletedCollection()
    {
        var now = DateTime.UtcNow;
        var status = new FloridaBulkCollectionStatus(
            "Completed", null, now.AddHours(-1), now, null, Guid.NewGuid(),
            [new("capture.json", "complete", 500, 0) { ExpectedRows = 500 }]);

        var metrics = CollectionControlCenterService.CalculateProgress(
            status, 500, now.AddMinutes(-1), now);

        Assert.Equal(100, metrics.Percent);
        Assert.Null(metrics.EstimatedRemaining);
    }

    [Theory]
    [InlineData("Oklahoma", true)]
    [InlineData("Pennsylvania", true)]
    [InlineData("Tennessee", false)]
    [InlineData("Florida", false)]
    [InlineData("Georgia", false)]
    public void WorkerTypeSeparatesBrowserAndHttpCollectors(string state, bool browser) =>
        Assert.Equal(browser, CollectionControlCenterService.IsBrowser(state));

    [Theory]
    [InlineData(false, false, false, "Manual file import")]
    [InlineData(true, true, true, "Headed browser collector")]
    [InlineData(true, false, true, "HTTP / API collector")]
    [InlineData(true, false, false, "Official file download")]
    public void WorkerTypeIncludesADescription(
        bool supportsDownload, bool browserCollector, bool directHttpCollector, string expectedType)
    {
        var worker = CollectionControlCenterService.DescribeWorker(
            supportsDownload, browserCollector, directHttpCollector);

        Assert.Equal(expectedType, worker.Type);
        Assert.NotEmpty(worker.Description);
    }

    [Theory]
    [InlineData("New Jersey", true)]
    [InlineData("Pennsylvania", true)]
    [InlineData("Oklahoma", false)]
    [InlineData("Florida", false)]
    public void IpRotationClassificationMatchesSharedEgressRisk(string state, bool expected) =>
        Assert.Equal(expected, CollectionControlCenterService.IsIpRotationSensitive(state));

    [Fact]
    public void IpRotationSensitiveCollectorsRunExclusively()
    {
        Assert.True(CollectionControlCenterService.CanRunAlongside("Pennsylvania", []));
        Assert.False(CollectionControlCenterService.CanRunAlongside("Pennsylvania", ["Oklahoma"]));
        Assert.False(CollectionControlCenterService.CanRunAlongside("Oklahoma", ["Pennsylvania"]));
        Assert.False(CollectionControlCenterService.CanRunAlongside("New Jersey", ["Pennsylvania"]));
        Assert.True(CollectionControlCenterService.CanRunAlongside("Florida", ["Oklahoma"]));
    }

    [Theory]
    [InlineData("Running", "Oklahoma security verification is visible; complete it in the collector browser", true)]
    [InlineData("Running", "Nebraska Active Broker: complete the normal verification code and click Search", true)]
    [InlineData("Running", "New Jersey automated-access challenge is visible; restoring a fresh session", true)]
    [InlineData("Running", "Opening lookup; complete any normal access challenge if shown", false)]
    [InlineData("Running", "Oklahoma collector browser remains open while verification or the registry loads", false)]
    [InlineData("Running", "Wisconsin collector browser remains open while verification or the lookup loads", false)]
    [InlineData("Running", "Browser remains open while the registry loads", false)]
    [InlineData("Cancelled", "Oklahoma security verification is visible", false)]
    public void VerificationWarningOnlyBlinksForActiveChallenges(
        string state, string message, bool expected)
    {
        var status = new FloridaBulkCollectionStatus(
            state, null, DateTime.UtcNow, null, null, null, [])
        {
            CurrentProgress = message
        };

        Assert.Equal(expected, CollectionControlCenterService.IsHumanVerificationRequired(status));
    }

    [Theory]
    [InlineData(29, "Waiting for verification")]
    [InlineData(31, "Parked for verification")]
    [InlineData(1450, "Verification expired; manual resume required")]
    public void VerificationPolicyPreservesTheCampaignAcrossWaitPhases(
        int elapsedMinutes, string expected)
    {
        var now = DateTime.UtcNow;

        Assert.Equal(expected, BulkRosterHumanVerification.Phase(
            now.AddMinutes(-elapsedMinutes), now));
    }

    [Fact]
    public void SchedulingRecommendationsUseRunEvidenceAndIsolationRisk()
    {
        CollectionControlCenterRow Row(string state, bool browser, bool exclusive) =>
            new(state, new FloridaBulkCollectionStatus(
                "Cancelled", null, null, null, null, null, []),
                true, browser, "worker", "description", null, false, exclusive,
                "Available", 0, 0, null, null, null, null);

        var rows = new[]
        {
            Row("New Jersey", true, true),
            Row("Florida", false, false)
        };
        var history = new[]
        {
            new CollectionControlCenterHistory(
                "Florida", "Completed", DateTime.UtcNow.AddHours(-2), DateTime.UtcNow,
                2000, 0, 0, null, Guid.NewGuid(), RecordsPerHour: 1000),
            new CollectionControlCenterHistory(
                "Florida", "Completed", DateTime.UtcNow.AddDays(-2).AddHours(-2), DateTime.UtcNow.AddDays(-2),
                2000, 0, 0, null, Guid.NewGuid(), RecordsPerHour: 1000)
        };

        var recommendations = CollectionControlCenterService.BuildRecommendations(rows, history);

        Assert.Equal("Solo", recommendations.Single(item => item.State == "New Jersey").Strategy);
        var florida = recommendations.Single(item => item.State == "Florida");
        Assert.Equal("Parallel candidate", florida.Strategy);
        Assert.Equal(2, florida.EvidenceRuns);
        Assert.Equal(1000, florida.RecordsPerHour);
    }
}
