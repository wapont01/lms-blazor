using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public class RegulatoryDirectoryServiceTests
{
    [Fact]
    public async Task NewMexicoHistoryIncludesApprovedLegacySnapshotsButNotPendingOnes()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var old = new RegulatoryDataSnapshot
        {
            State = "New Mexico", SourceName = "Legacy", SourceUrl = "https://example.test",
            ParserVersion = "legacy", Status = RegulatorySnapshotStatuses.Approved
        };
        var pending = new RegulatoryDataSnapshot
        {
            State = "New Mexico", SourceName = "Pending", SourceUrl = "https://example.test",
            ParserVersion = "legacy", Status = RegulatorySnapshotStatuses.PendingReview
        };
        fixture.DbContext.RegulatoryDataSnapshots.AddRange(old, pending);
        fixture.DbContext.RegulatoryLicensees.Add(new RegulatoryLicensee
        {
            Snapshot = old, State = "New Mexico", LicenseNumber = "123", Name = "Example"
        });
        await fixture.DbContext.SaveChangesAsync();

        var history = await fixture.Service.GetFloridaRosterHistoryAsync(state: "New Mexico");
        Assert.Contains(history, row => row.SnapshotId == old.Id);
        Assert.DoesNotContain(history, row => row.SnapshotId == pending.Id);
        Assert.Single(await fixture.Service.GetFloridaRosterRecordsAsync(old.Id, state: "New Mexico"));
        Assert.Empty(await fixture.Service.GetFloridaRosterRecordsAsync(pending.Id, state: "New Mexico"));
    }

    [Fact]
    public async Task GetCampaignStateOptionsAsync_ReturnsAllUsStatesAndApprovedAdditionalJurisdictions()
    {
        await using var fixture = await TestFixture.CreateAsync();
        fixture.DbContext.RegulatoryDataSnapshots.AddRange(
            new RegulatoryDataSnapshot { State = "Puerto Rico", SourceName = "Puerto Rico source", SourceUrl = "https://example.test/pr", Status = RegulatorySnapshotStatuses.Approved },
            new RegulatoryDataSnapshot { State = "American Samoa", SourceName = "American Samoa pending", SourceUrl = "https://example.test/as", Status = RegulatorySnapshotStatuses.PendingReview });
        await fixture.DbContext.SaveChangesAsync();

        var states = await fixture.Service.GetCampaignStateOptionsAsync();

        Assert.Equal(1, states.Count(state => state == "Texas"));
        Assert.Contains("Alabama", states);
        Assert.Contains("Wyoming", states);
        Assert.Contains("Puerto Rico", states);
        Assert.DoesNotContain("American Samoa", states);
    }

    [Fact]
    public async Task TryAutoLinkLicenseAsync_LeavesAmbiguousLicenseNumberUnlinked_ThenUsesMatchingLicenseType()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var user = await fixture.DbContext.UserAccounts.FirstAsync();
        user.LicenseType = null;
        user.LicenseStatus = null;
        user.InitialLicensureDate = null;
        user.LicenseRenewalDueDate = null;

        var snapshot = new RegulatoryDataSnapshot
        {
            State = "California",
            SourceName = "California DRE education information only",
            SourceUrl = "https://dre.ca.gov/Licensees/ExamineeLicenseeListDataFiles.html",
            RetrievedAtUtc = new DateTime(2026, 10, 10, 0, 32, 13, DateTimeKind.Utc),
            Status = RegulatorySnapshotStatuses.Approved
        };
        var salesperson = new RegulatoryLicensee
        {
            Snapshot = snapshot,
            State = "California",
            LicenseNumber = "00001234",
            Name = "Jane Doe",
            LicenseType = "Salesperson"
        };
        var officer = new RegulatoryLicensee
        {
            Snapshot = snapshot,
            State = "California",
            LicenseNumber = "00001234",
            Name = "Jane Doe",
            LicenseType = "Officer"
        };
        fixture.DbContext.RegulatoryDataSnapshots.Add(snapshot);
        fixture.DbContext.RegulatoryLicensees.AddRange(salesperson, officer);
        await fixture.DbContext.SaveChangesAsync();

        Assert.False(await fixture.Service.TryAutoLinkLicenseAsync(user.Id, "California", "00001234"));
        Assert.False(await fixture.DbContext.UserRegulatoryLicenseLinks.AnyAsync(link => link.UserAccountId == user.Id));

        user.LicenseType = "Officer";
        await fixture.DbContext.SaveChangesAsync();
        Assert.True(await fixture.Service.TryAutoLinkLicenseAsync(user.Id, "California", "00001234"));

        var link = await fixture.DbContext.UserRegulatoryLicenseLinks.SingleAsync(candidate => candidate.UserAccountId == user.Id);
        Assert.Equal(officer.Id, link.RegulatoryLicenseeId);
    }

    [Fact]
    public async Task RegulatoryComplianceService_UsesApprovedLinkAndEffectiveStatePolicies()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var admin = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "admin@wlr.com");
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.learner@wlr.com");
        var snapshot = new RegulatoryDataSnapshot
        {
            State = "North Carolina",
            SourceName = "NCREC",
            SourceUrl = "https://license.ncrec.gov/example",
            RetrievedAtUtc = new DateTime(2026, 8, 28, 0, 0, 0, DateTimeKind.Utc)
        };
        var licensee = new RegulatoryLicensee
        {
            Snapshot = snapshot,
            State = "North Carolina",
            LicenseNumber = "363756",
            Name = "BREZEAULT, REMY YANICK ISAAC",
            LicenseType = "BROKER",
            LicenseLevel = "PB",
            LicenseStatus = "ACTIVE",
            LicenseRenewalDate = new DateOnly(2026, 5, 26)
        };
        fixture.DbContext.RegulatoryDataSnapshots.Add(snapshot);
        fixture.DbContext.RegulatoryLicensees.Add(licensee);
        fixture.DbContext.CourseEligibilityPolicies.AddRange(
            new CourseEligibilityPolicy
            {
                State = "North Carolina",
                LicenseLevel = "PB",
                ComplianceType = CourseComplianceTypes.Postlicensing,
                EffectiveFrom = new DateOnly(2026, 1, 1),
                EligibilityMessage = "North Carolina postlicensing courses are available for provisional brokers."
            },
            new CourseEligibilityPolicy
            {
                State = "North Carolina",
                LicenseLevel = "B",
                ComplianceType = CourseComplianceTypes.ContinuingEducation,
                EffectiveFrom = new DateOnly(2026, 1, 1),
                EligibilityMessage = "Broker-only continuing education."
            });
        await fixture.DbContext.SaveChangesAsync();

        Assert.False(await fixture.ComplianceService.LinkUserToApprovedLicenseAsync(learner.Id, licensee.Id, admin.Id, admin.Email));

        snapshot.Status = RegulatorySnapshotStatuses.Approved;
        await fixture.DbContext.SaveChangesAsync();
        Assert.True(await fixture.ComplianceService.LinkUserToApprovedLicenseAsync(learner.Id, licensee.Id, admin.Id, admin.Email));

        var status = await fixture.ComplianceService.GetUserComplianceStatusAsync(learner.Id, new DateOnly(2026, 8, 28));

        Assert.NotNull(status);
        Assert.Equal("363756", status!.LicenseNumber);
        Assert.Equal("PB", status.LicenseLevel);
        Assert.Single(status.RecommendedCourseMessages);
        Assert.Contains("postlicensing", status.RecommendedCourseMessages[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetCampaignFirmTargetsAsync_RanksApprovedFirmsByUpcomingRenewals()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var snapshot = new RegulatoryDataSnapshot
        {
            State = "Texas",
            SourceName = "TREC sample",
            SourceUrl = "https://www.trec.texas.gov/campaign-test",
            RetrievedAtUtc = new DateTime(2026, 9, 20, 0, 0, 0, DateTimeKind.Utc),
            Status = RegulatorySnapshotStatuses.Approved
        };
        var soonFirm = new RegulatoryFirm
        {
            Snapshot = snapshot,
            State = "Texas",
            LicenseNumber = "9000001-BB",
            LegalName = "Soon Renewal Realty",
            QualifyingBrokerName = "Casey Broker",
            LicenseRenewalDate = today.AddMonths(1)
        };
        var laterFirm = new RegulatoryFirm
        {
            Snapshot = snapshot,
            State = "Texas",
            LicenseNumber = "9000002-BB",
            LegalName = "Later Renewal Realty"
        };
        var soonAgent = new RegulatoryLicensee
        {
            Snapshot = snapshot,
            State = "Texas",
            LicenseNumber = "100001-SA",
            Name = "Amy Agent",
            LicenseRenewalDate = today.AddMonths(2)
        };
        var laterBroker = new RegulatoryLicensee
        {
            Snapshot = snapshot,
            State = "Texas",
            LicenseNumber = "100002-B",
            Name = "Blake Broker",
            LicenseRenewalDate = today.AddMonths(20)
        };
        fixture.DbContext.RegulatoryDataSnapshots.Add(snapshot);
        fixture.DbContext.RegulatoryFirms.AddRange(soonFirm, laterFirm);
        fixture.DbContext.RegulatoryLicensees.AddRange(soonAgent, laterBroker);
        fixture.DbContext.RegulatoryFirmLicenseeAffiliations.AddRange(
            new RegulatoryFirmLicenseeAffiliation { Snapshot = snapshot, Firm = soonFirm, Licensee = soonAgent },
            new RegulatoryFirmLicenseeAffiliation { Snapshot = snapshot, Firm = laterFirm, Licensee = laterBroker, IsBrokerInCharge = true });
        await fixture.DbContext.SaveChangesAsync();

        var targets = await fixture.Service.GetCampaignFirmTargetsAsync("Texas");

        Assert.Equal(2, targets.Count);
        Assert.Equal("Soon Renewal Realty", targets[0].FirmName);
        Assert.Equal("Casey Broker", targets[0].BrokerName);
        Assert.Equal(today.AddMonths(1), targets[0].NextRenewalDate);
        Assert.Equal(2, targets[0].RenewalsWithinTwelveMonths);
        Assert.Equal("Blake Broker", targets[1].BrokerName);
        Assert.Equal(0, targets[1].RenewalsWithinTwelveMonths);
    }

    [Fact]
    public async Task GetCampaignFirmTargetsAsync_DerivesWestVirginiaRenewalsOnlyWhenRosterDateIsMissing()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        Assert.True(StateLicenseRenewalPolicyCatalog.TryCalculateNextRenewalDate(
            "West Virginia", "Salesperson", today, out var derivedDate));

        var snapshot = new RegulatoryDataSnapshot
        {
            State = "West Virginia",
            SourceName = "West Virginia licensing sample",
            SourceUrl = "https://rec.wv.gov/campaign-test",
            RetrievedAtUtc = DateTime.UtcNow,
            Status = RegulatorySnapshotStatuses.Approved
        };
        var derivedFirm = new RegulatoryFirm
        {
            Snapshot = snapshot,
            State = "West Virginia",
            LicenseNumber = "WV-FIRM-DERIVED",
            LegalName = "Derived Renewal Realty"
        };
        var authoritativeFirm = new RegulatoryFirm
        {
            Snapshot = snapshot,
            State = "West Virginia",
            LicenseNumber = "WV-FIRM-AUTHORITATIVE",
            LegalName = "Roster Renewal Realty"
        };
        var unknownFirm = new RegulatoryFirm
        {
            Snapshot = snapshot,
            State = "West Virginia",
            LicenseNumber = "WV-FIRM-UNKNOWN",
            LegalName = "Unknown Renewal Realty"
        };
        var dualCategoryFirm = new RegulatoryFirm
        {
            Snapshot = snapshot,
            State = "West Virginia",
            LicenseNumber = "WV-FIRM-DUAL-CATEGORY",
            LegalName = "Dual Category Realty"
        };
        var derivedLicensee = new RegulatoryLicensee
        {
            Snapshot = snapshot,
            State = "West Virginia",
            LicenseNumber = "WV-SALESPERSON-1",
            Name = "Derived Licensee",
            LicenseType = "Salesperson"
        };
        var authoritativeLicensee = new RegulatoryLicensee
        {
            Snapshot = snapshot,
            State = "West Virginia",
            LicenseNumber = "WV-BROKER-1",
            Name = "Roster Licensee",
            LicenseType = "Broker",
            LicenseRenewalDate = today.AddDays(5)
        };
        var unknownLicensee = new RegulatoryLicensee
        {
            Snapshot = snapshot,
            State = "West Virginia",
            LicenseNumber = "WV-UNKNOWN-1",
            Name = "Unclassified Licensee",
            LicenseType = "Unclassified"
        };
        var dualCategoryLicensee = new RegulatoryLicensee
        {
            Snapshot = snapshot,
            State = "West Virginia",
            LicenseNumber = "WV-DUAL-CATEGORY-1",
            Name = "Dual Category Licensee",
            LicenseType = "Broker, Associate Broker",
            LicenseLevel = "Broker"
        };

        fixture.DbContext.RegulatoryDataSnapshots.Add(snapshot);
        fixture.DbContext.RegulatoryFirms.AddRange(derivedFirm, authoritativeFirm, unknownFirm, dualCategoryFirm);
        fixture.DbContext.RegulatoryLicensees.AddRange(derivedLicensee, authoritativeLicensee, unknownLicensee, dualCategoryLicensee);
        fixture.DbContext.RegulatoryFirmLicenseeAffiliations.AddRange(
            new RegulatoryFirmLicenseeAffiliation { Snapshot = snapshot, Firm = derivedFirm, Licensee = derivedLicensee },
            new RegulatoryFirmLicenseeAffiliation { Snapshot = snapshot, Firm = authoritativeFirm, Licensee = authoritativeLicensee },
            new RegulatoryFirmLicenseeAffiliation { Snapshot = snapshot, Firm = unknownFirm, Licensee = unknownLicensee },
            new RegulatoryFirmLicenseeAffiliation { Snapshot = snapshot, Firm = dualCategoryFirm, Licensee = dualCategoryLicensee });
        await fixture.DbContext.SaveChangesAsync();

        var targets = await fixture.Service.GetCampaignFirmTargetsAsync("West Virginia");
        var derivedTarget = Assert.Single(targets, target => target.FirmName == derivedFirm.LegalName);
        var authoritativeTarget = Assert.Single(targets, target => target.FirmName == authoritativeFirm.LegalName);
        var unknownTarget = Assert.Single(targets, target => target.FirmName == unknownFirm.LegalName);
        var dualCategoryTarget = Assert.Single(targets, target => target.FirmName == dualCategoryFirm.LegalName);

        Assert.Equal(derivedDate, derivedTarget.NextRenewalDate);
        Assert.Equal(LicenseDateProvenance.Derived, derivedTarget.RenewalDateSource);
        Assert.Equal(derivedDate <= today.AddYears(1) ? 1 : 0, derivedTarget.RenewalsWithinTwelveMonths);
        Assert.Equal(authoritativeLicensee.LicenseRenewalDate, authoritativeTarget.NextRenewalDate);
        Assert.Equal(LicenseDateProvenance.Authoritative, authoritativeTarget.RenewalDateSource);
        Assert.Null(unknownTarget.NextRenewalDate);
        Assert.Null(unknownTarget.RenewalDateSource);
        Assert.Equal(0, unknownTarget.RenewalsWithinTwelveMonths);
        Assert.Equal(derivedDate, dualCategoryTarget.NextRenewalDate);
        Assert.Equal(LicenseDateProvenance.Derived, dualCategoryTarget.RenewalDateSource);
    }

    [Fact]
    public async Task DirectoryQueriesUseOnlyCurrentPublishedWestVirginiaSnapshot()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var now = DateTime.UtcNow;
        var previousSnapshot = new RegulatoryDataSnapshot
        {
            State = "West Virginia",
            SourceName = "Previous West Virginia roster",
            SourceUrl = "https://rec.wv.gov/previous-roster",
            RetrievedAtUtc = now.AddDays(-2),
            ActivatedAtUtc = now.AddDays(-2),
            Status = RegulatorySnapshotStatuses.Approved
        };
        var currentSnapshot = new RegulatoryDataSnapshot
        {
            State = "West Virginia",
            SourceName = "Current West Virginia roster",
            SourceUrl = "https://rec.wv.gov/current-roster",
            RetrievedAtUtc = now.AddDays(-3),
            ActivatedAtUtc = now.AddDays(-1),
            Status = RegulatorySnapshotStatuses.Approved
        };
        var pendingSnapshot = new RegulatoryDataSnapshot
        {
            State = "West Virginia",
            SourceName = "Pending West Virginia roster",
            SourceUrl = "https://rec.wv.gov/pending-roster",
            RetrievedAtUtc = now,
            Status = RegulatorySnapshotStatuses.PendingReview
        };
        var otherStateSnapshot = new RegulatoryDataSnapshot
        {
            State = "North Carolina",
            SourceName = "Approved North Carolina sample",
            SourceUrl = "https://example.test/nc",
            RetrievedAtUtc = now,
            Status = RegulatorySnapshotStatuses.Approved
        };
        var previousLicensee = new RegulatoryLicensee
        {
            Snapshot = previousSnapshot,
            State = "West Virginia",
            LicenseNumber = "WV-001",
            Name = "Previous Licensee"
        };
        var currentLicensee = new RegulatoryLicensee
        {
            Snapshot = currentSnapshot,
            State = "West Virginia",
            LicenseNumber = "WV-001",
            Name = "Current Licensee"
        };
        var previousFirm = new RegulatoryFirm
        {
            Snapshot = previousSnapshot,
            State = "West Virginia",
            LicenseNumber = "WV-FIRM-001",
            LegalName = "Previous Realty"
        };
        var currentFirm = new RegulatoryFirm
        {
            Snapshot = currentSnapshot,
            State = "West Virginia",
            LicenseNumber = "WV-FIRM-001",
            LegalName = "Current Realty"
        };

        fixture.DbContext.RegulatoryDataSnapshots.AddRange(previousSnapshot, currentSnapshot, pendingSnapshot, otherStateSnapshot);
        fixture.DbContext.RegulatoryLicensees.AddRange(previousLicensee, currentLicensee);
        fixture.DbContext.RegulatoryFirms.AddRange(previousFirm, currentFirm);
        fixture.DbContext.RegulatoryLicensees.AddRange(
            new RegulatoryLicensee { Snapshot = previousSnapshot, State = "West Virginia", LicenseNumber = "WV-REMOVED", Name = "Historical Only" },
            new RegulatoryLicensee { Snapshot = pendingSnapshot, State = "West Virginia", LicenseNumber = "WV-PENDING", Name = "Pending Only" },
            new RegulatoryLicensee { Snapshot = otherStateSnapshot, State = "North Carolina", LicenseNumber = "NC-001", Name = "Other State Licensee" });
        fixture.DbContext.RegulatoryFirms.AddRange(
            new RegulatoryFirm { Snapshot = previousSnapshot, State = "West Virginia", LicenseNumber = "WV-FIRM-REMOVED", LegalName = "Historical Only Realty" },
            new RegulatoryFirm { Snapshot = pendingSnapshot, State = "West Virginia", LicenseNumber = "WV-FIRM-PENDING", LegalName = "Pending Only Realty" },
            new RegulatoryFirm { Snapshot = otherStateSnapshot, State = "North Carolina", LicenseNumber = "NC-FIRM-001", LegalName = "Other State Realty" });
        fixture.DbContext.RegulatoryFirmLicenseeAffiliations.AddRange(
            new RegulatoryFirmLicenseeAffiliation
            {
                Snapshot = previousSnapshot,
                Firm = previousFirm,
                Licensee = previousLicensee
            },
            new RegulatoryFirmLicenseeAffiliation
            {
                Snapshot = currentSnapshot,
                Firm = currentFirm,
                Licensee = currentLicensee
            });
        await fixture.DbContext.SaveChangesAsync();

        var latestSnapshot = await fixture.Service.GetLatestApprovedSnapshotAsync("West Virginia");
        Assert.Equal(currentSnapshot.Id, latestSnapshot!.Id);

        var stateLicensees = await fixture.Service.GetApprovedLicenseesAsync("West Virginia");
        Assert.Equal("Current Licensee", Assert.Single(stateLicensees).Name);
        Assert.Null(stateLicensees[0].LinkedUserId);
        var allLicensees = await fixture.Service.GetApprovedLicenseesAsync();
        Assert.Equal("Current Licensee", Assert.Single(allLicensees, licensee => licensee.State == "West Virginia").Name);
        Assert.Contains(allLicensees, licensee => licensee.Name == "Other State Licensee");

        var stateTargets = await fixture.Service.GetCampaignFirmTargetsAsync("West Virginia");
        Assert.Equal("Current Realty", Assert.Single(stateTargets).FirmName);
        var allTargets = await fixture.Service.GetCampaignFirmTargetsAsync();
        Assert.Equal("Current Realty", Assert.Single(allTargets, target => target.State == "West Virginia").FirmName);
        Assert.Contains(allTargets, target => target.FirmName == "Other State Realty");

        var user = await fixture.DbContext.UserAccounts.SingleAsync(candidate => candidate.Email == "william.learner@wlr.com");
        user.LicenseType = null;
        user.LicenseStatus = null;
        user.InitialLicensureDate = null;
        user.LicenseRenewalDueDate = null;
        await fixture.DbContext.SaveChangesAsync();
        Assert.True(await fixture.Service.TryAutoLinkLicenseAsync(user.Id, "West Virginia", "WV-001"));
        var link = await fixture.DbContext.UserRegulatoryLicenseLinks.SingleAsync(candidate => candidate.UserAccountId == user.Id);
        Assert.Equal(currentLicensee.Id, link.RegulatoryLicenseeId);
        Assert.Equal(2, await fixture.DbContext.RegulatoryLicensees.CountAsync(licensee => licensee.SnapshotId == previousSnapshot.Id));
        Assert.Equal(2, await fixture.DbContext.RegulatoryFirms.CountAsync(firm => firm.SnapshotId == previousSnapshot.Id));
    }

    [Fact]
    public async Task GetCampaignFirmTargetsAsync_ReturnsAllWestVirginiaBranchesForCsvSizedRequests()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var snapshot = new RegulatoryDataSnapshot
        {
            State = "West Virginia",
            SourceName = "West Virginia active roster",
            SourceUrl = "https://rec.wv.gov/campaign-export-test",
            RetrievedAtUtc = DateTime.UtcNow,
            Status = RegulatorySnapshotStatuses.Approved
        };
        var firms = Enumerable.Range(1, 2_006)
            .Select(index => new RegulatoryFirm
            {
                Snapshot = snapshot,
                State = "West Virginia",
                LicenseNumber = $"{index:000000}-00",
                LegalName = $"West Virginia Branch {index}"
            })
            .ToList();

        fixture.DbContext.RegulatoryDataSnapshots.Add(snapshot);
        fixture.DbContext.RegulatoryFirms.AddRange(firms);
        await fixture.DbContext.SaveChangesAsync();

        var targets = await fixture.Service.GetCampaignFirmTargetsAsync("West Virginia", take: 10_000);

        Assert.Equal(2_006, targets.Count);
        Assert.All(targets, target => Assert.Equal("West Virginia", target.State));
    }

    [Fact]
    public async Task ImportAsync_PersistsPendingSnapshotAndApprovalMakesItCurrent()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var admin = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "admin@wlr.com");

        var snapshot = await fixture.Service.ImportAsync(new RegulatorySnapshotImport(
            "North Carolina",
            "North Carolina Real Estate Commission",
            "https://license.ncrec.gov/ncrec/oecgi3.exe/O4W_BROKERS_BY_FIRM_NEW",
            new DateTime(2026, 8, 28, 0, 0, 0, DateTimeKind.Utc),
            AcquisitionCost: 12.50m,
            ParserVersion: "ncrec-bic-v1",
            Firms:
            [
                new RegulatoryFirmImport(
                    "C20134",
                    "5 POINTS REALTY GROUP LLC",
                    "5 POINTS REALTY",
                    "ACTIVE",
                    "2200 THE PLAZA, CHARLOTTE, NC 28205-3036",
                    "DONEY, MICHAEL JASON",
                    [
                        new RegulatoryLicenseeImport(
                            "250791",
                            "WILSON JR, EDWIN PEEBLES",
                            "BROKER",
                            "B",
                            "ACTIVE",
                            new DateOnly(2026, 6, 15),
                            4,
                            4,
                            null,
                            true,
                            true,
                            null),
                        new RegulatoryLicenseeImport(
                            "363756",
                            "BREZEAULT, REMY YANICK ISAAC",
                            "BROKER",
                            "PB",
                            "ACTIVE",
                            new DateOnly(2026, 5, 26),
                            null,
                            null,
                            null,
                            false,
                            false,
                            "WILSON JR, EDWIN PEEBLES")
                    ])
            ]));

        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, snapshot.Status);
        Assert.Equal(1, await fixture.DbContext.RegulatoryFirms.CountAsync());
        Assert.Equal(2, await fixture.DbContext.RegulatoryLicensees.CountAsync());
        Assert.Equal(2, await fixture.DbContext.RegulatoryFirmLicenseeAffiliations.CountAsync());

        var approved = await fixture.Service.ApproveAsync(snapshot.Id, admin.Id, admin.Email);
        var latest = await fixture.Service.GetLatestApprovedSnapshotAsync("North Carolina");

        Assert.True(approved);
        Assert.NotNull(latest);
        Assert.Equal(snapshot.Id, latest!.Id);
        Assert.Equal(RegulatorySnapshotStatuses.Approved, latest.Status);
        Assert.Equal(12.50m, latest.AcquisitionCost);
        var summary = Assert.Single(await fixture.Service.GetRecentSnapshotsAsync());
        Assert.Equal(snapshot.Id, summary.SnapshotId);
        Assert.Equal(1, summary.FirmCount);
        Assert.Equal(2, summary.LicenseeCount);
        Assert.Contains(await fixture.DbContext.AuditLogs.ToListAsync(), entry => entry.Action == "regulatory-snapshot.approved");
    }

    [Fact]
    public async Task ApproveAsync_AllowsLicenseeOnlySnapshotsButRejectsEmptySnapshots()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var admin = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "admin@wlr.com");
        var licenseeOnlySnapshot = new RegulatoryDataSnapshot
        {
            State = "Nevada",
            SourceName = "NRED active licensees",
            SourceUrl = "https://red.nv.gov/",
            RetrievedAtUtc = new DateTime(2026, 9, 26, 0, 0, 0, DateTimeKind.Utc),
            Status = RegulatorySnapshotStatuses.PendingReview
        };
        licenseeOnlySnapshot.Licensees.Add(new RegulatoryLicensee
        {
            Snapshot = licenseeOnlySnapshot,
            State = "Nevada",
            LicenseNumber = "S.000001",
            Name = "TEST LICENSEE",
            LicenseType = "Salesperson",
            LicenseStatus = "Active"
        });
        var emptySnapshot = new RegulatoryDataSnapshot
        {
            State = "Empty",
            SourceName = "Empty capture",
            SourceUrl = "https://example.test/empty",
            RetrievedAtUtc = DateTime.UtcNow,
            Status = RegulatorySnapshotStatuses.PendingReview
        };
        fixture.DbContext.RegulatoryDataSnapshots.AddRange(licenseeOnlySnapshot, emptySnapshot);
        await fixture.DbContext.SaveChangesAsync();

        Assert.True(await fixture.Service.ApproveAsync(licenseeOnlySnapshot.Id, admin.Id, admin.Email));
        Assert.False(await fixture.Service.ApproveAsync(emptySnapshot.Id, admin.Id, admin.Email));
        Assert.Equal(RegulatorySnapshotStatuses.Approved, licenseeOnlySnapshot.Status);
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, emptySnapshot.Status);
    }

    [Fact]
    public async Task LinkLicenseeToUserAsync_CopiesVerifiedLicenseFactsAndAuditsLink()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var admin = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "admin@wlr.com");
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "sofia.martinez.fl@wlr.com");
        var snapshot = new RegulatoryDataSnapshot
        {
            State = "Florida",
            SourceName = "DBPR",
            SourceUrl = "https://example.test/dbpr",
            RetrievedAtUtc = DateTime.UtcNow,
            Status = RegulatorySnapshotStatuses.Approved
        };
        var licensee = new RegulatoryLicensee
        {
            Snapshot = snapshot,
            State = "Florida",
            LicenseNumber = "SL999999",
            Name = "SOFIA MARTINEZ",
            LicenseType = "SL",
            LicenseStatus = "Current",
            LicenseIssuedDate = new DateOnly(2025, 4, 1),
            LicenseRenewalDate = new DateOnly(2027, 3, 31)
        };
        fixture.DbContext.RegulatoryDataSnapshots.Add(snapshot);
        fixture.DbContext.RegulatoryLicensees.Add(licensee);
        await fixture.DbContext.SaveChangesAsync();

        Assert.True(await fixture.Service.LinkLicenseeToUserAsync(learner.Id, licensee.Id, admin.Id, admin.Email));

        var linkedUser = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Id == learner.Id);
        Assert.Equal("SL999999", linkedUser.LicenseNumber);
        Assert.Equal("Florida", linkedUser.State);
        Assert.Equal(new DateTime(2025, 4, 1), linkedUser.InitialLicensureDate);
        Assert.Equal(new DateTime(2027, 3, 31), linkedUser.LicenseRenewalDueDate);
        Assert.Contains(await fixture.DbContext.AuditLogs.ToListAsync(), entry => entry.Action == "regulatory-license.linked");
    }

    [Fact]
    public async Task IncrementalNewMexicoSnapshotUsesSharedRecordsForReviewApprovalAndLinks()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var db = fixture.DbContext;
        var previous = new RegulatoryDataSnapshot
        {
            State = "New Mexico", Status = RegulatorySnapshotStatuses.Approved,
            ParserVersion = NewMexicoRldCapture.ParserVersion, RetrievedAtUtc = DateTime.UtcNow.AddDays(-1)
        };
        var incoming = new RegulatoryDataSnapshot
        {
            State = "New Mexico", Status = RegulatorySnapshotStatuses.PendingReview,
            ParserVersion = NewMexicoRldCapture.ParserVersion, RetrievedAtUtc = DateTime.UtcNow
        };
        var unchanged = new RegulatoryLicensee
        {
            Snapshot = previous, State = "New Mexico", LicenseNumber = "1234", Name = "Synthetic Shared Broker",
            LicenseType = "Associate Broker", SourceLicenseType = "Associate Broker", LicenseStatus = "Active"
        };
        var absent = new RegulatoryLicensee
        {
            Snapshot = previous, State = "New Mexico", LicenseNumber = "9999", Name = "Synthetic Absent Broker",
            LicenseType = "Associate Broker", LicenseStatus = "Active"
        };
        var firm = new RegulatoryFirm
        {
            Snapshot = previous, State = "New Mexico", LicenseNumber = "F1", LegalName = "Synthetic Firm",
            LicenseStatus = "Active"
        };
        db.RegulatoryDataSnapshots.AddRange(previous, incoming);
        db.RegulatoryLicensees.AddRange(unchanged, absent);
        db.RegulatoryFirms.Add(firm);
        db.NewMexicoRosterSnapshots.Add(new() { SnapshotId = incoming.Id });
        db.NewMexicoRosterLicensees.Add(new() { SnapshotId = incoming.Id, LicenseeId = unchanged.Id });
        db.NewMexicoRosterFirms.Add(new() { SnapshotId = incoming.Id, FirmId = firm.Id });
        await db.SaveChangesAsync();

        var stats = await new RegulatoryStatisticsService(db).GetAsync("New Mexico", incoming.Id);
        Assert.Contains(stats.Records, row => row.LicenseNumber == "1234" && row.Classification == "Unchanged");
        Assert.Contains(stats.Records, row => row.LicenseNumber == "9999" && row.Classification == "Not observed");
        var history = await fixture.Service.GetRecentSnapshotsAsync();
        Assert.Contains(history, row => row.SnapshotId == incoming.Id && row.LicenseeCount == 1 && row.FirmCount == 1);
        var admin = await db.UserAccounts.FirstAsync(user => user.Role == "Admin");
        var learner = await db.UserAccounts.FirstAsync(user => user.Role == "Learner");
        Assert.True(await fixture.Service.ApproveAsync(incoming.Id, admin.Id, admin.Email));
        Assert.Equal(unchanged.Id, Assert.Single(await fixture.Service.GetApprovedLicenseesAsync("New Mexico")).LicenseeId);
        Assert.Equal("Synthetic Firm", Assert.Single(await fixture.Service.GetCampaignFirmTargetsAsync("New Mexico")).FirmName);
        await fixture.Service.RestoreFloridaRosterAsync(previous.Id, incoming.Id, admin.Id, "Verify history", "New Mexico");
        Assert.Equal(2, (await fixture.Service.GetApprovedLicenseesAsync("New Mexico")).Count);
        await fixture.Service.RestoreFloridaRosterAsync(incoming.Id, previous.Id, admin.Id, "Restore current", "New Mexico");
        Assert.Equal(unchanged.Id, Assert.Single(await fixture.Service.GetFloridaRosterRecordsAsync(
            incoming.Id, state: "New Mexico")).Id);
        Assert.True(await fixture.Service.LinkLicenseeToUserAsync(learner.Id, unchanged.Id, admin.Id, admin.Email));
        var link = await db.UserRegulatoryLicenseLinks.SingleAsync(item => item.UserAccountId == learner.Id);
        Assert.Equal(incoming.Id, link.RegulatorySnapshotId);
        Assert.Equal(unchanged.Id, link.RegulatoryLicenseeId);
        Assert.False(await fixture.Service.LinkLicenseeToUserAsync(learner.Id, absent.Id, admin.Id, admin.Email));
        Assert.True(await fixture.ComplianceService.LinkUserToApprovedLicenseAsync(
            learner.Id, unchanged.Id, admin.Id, admin.Email));
        Assert.Equal(incoming.Id, (await db.UserRegulatoryLicenseLinks.SingleAsync(
            item => item.UserAccountId == learner.Id)).RegulatorySnapshotId);
        Assert.False(await fixture.ComplianceService.LinkUserToApprovedLicenseAsync(
            learner.Id, absent.Id, admin.Id, admin.Email));
    }

    private sealed class TestFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        public ApplicationDbContext DbContext { get; }
        public IRegulatoryDirectoryService Service { get; }
        public IRegulatoryComplianceService ComplianceService { get; }

        private TestFixture(SqliteConnection connection, ApplicationDbContext dbContext, IRegulatoryDirectoryService service, IRegulatoryComplianceService complianceService)
        {
            _connection = connection;
            DbContext = dbContext;
            Service = service;
            ComplianceService = complianceService;
        }

        public static async Task<TestFixture> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();

            var dbContext = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection)
                .Options);
            await dbContext.Database.EnsureCreatedAsync();

            var auditLogService = new AuditLogService(dbContext);
            var userAccountService = new UserAccountService(dbContext, auditLogService);
            await userAccountService.EnsureSeedUsersAsync();
            return new TestFixture(
                connection,
                dbContext,
                new RegulatoryDirectoryService(dbContext, auditLogService),
                new RegulatoryComplianceService(dbContext, auditLogService));
        }

        public async ValueTask DisposeAsync()
        {
            await DbContext.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}