using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Text;
using Xunit;

namespace Lms.Application.Tests.Services;

public class EnrollmentServiceTests
{
    [Fact]
    public async Task ConcurrentStudents_KeepIndependentCompletionStateInSameCourse()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lms-students-{Guid.NewGuid():N}.db");
        try
        {
            await using var fixture = await TestFixture.CreateAsync(path);
            var initialUser = await fixture.DbContext.UserAccounts.SingleAsync(x => x.Email == "william.guest@wlr.com");
            var graph = await fixture.CreateCourseGraphWithEnrollmentAsync(initialUser.Id, "Shared classroom");
            var students = Enumerable.Range(0, 8).Select(index => new UserAccount
            {
                Email = $"classroom-{index}@example.invalid", DisplayName = $"Synthetic Student {index}"
            }).ToArray();
            fixture.DbContext.UserAccounts.AddRange(students);
            fixture.DbContext.Enrollments.AddRange(students.Select(student => new Enrollment
            {
                UserAccountId = student.Id, CourseId = graph.CourseId
            }));
            await fixture.DbContext.SaveChangesAsync();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var work = students.Select(student => Task.Run(async () =>
            {
                await start.Task;
                await using var db = OpenIndependentContext(path);
                var audit = new AuditLogService(db);
                var service = new EnrollmentService(db, audit, new AssessmentService(db, audit), new SchoolProfileService(db, audit));
                foreach (var lessonId in graph.RequiredLessonIds)
                    await service.SetLessonCompletionAsync(student.Id, lessonId, true);
            })).ToArray();
            start.SetResult();
            await Task.WhenAll(work);
            await using var verification = OpenIndependentContext(path);
            foreach (var student in students)
            {
                var enrollment = await verification.Enrollments.SingleAsync(x =>
                    x.UserAccountId == student.Id && x.CourseId == graph.CourseId);
                Assert.Equal(100m, enrollment.ProgressPercent);
                Assert.True(enrollment.Completed);
                Assert.Equal(graph.RequiredLessonIds.Count,
                    await verification.LessonProgresses.CountAsync(x => x.UserAccountId == student.Id && x.Completed));
            }
            Assert.Equal(0m, (await verification.Enrollments.SingleAsync(x => x.Id == graph.EnrollmentId)).ProgressPercent);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ConcurrentLessonCompletion_PreservesBothLessonsAndAggregateProgress()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lms-progress-{Guid.NewGuid():N}.db");
        try
        {
            await using var fixture = await TestFixture.CreateAsync(path);
            var user = await fixture.DbContext.UserAccounts.SingleAsync(x => x.Email == "william.guest@wlr.com");
            var graph = await fixture.CreateCourseGraphWithEnrollmentAsync(user.Id, "Concurrent progress");
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var work = graph.RequiredLessonIds.Select(lessonId => Task.Run(async () =>
            {
                await start.Task;
                await using var db = OpenIndependentContext(path);
                var audit = new AuditLogService(db);
                var service = new EnrollmentService(db, audit, new AssessmentService(db, audit),
                    new SchoolProfileService(db, audit), new CourseActivityService(db));
                await service.SetLessonCompletionAsync(user.Id, lessonId, true);
            })).ToArray();
            start.SetResult();
            await Task.WhenAll(work);
            await using var verification = OpenIndependentContext(path);
            var enrollment = await verification.Enrollments.SingleAsync(x => x.Id == graph.EnrollmentId);
            Assert.Equal(100m, enrollment.ProgressPercent);
            Assert.True(enrollment.Completed);
            Assert.Equal(graph.RequiredLessonIds.Count,
                await verification.LessonProgresses.CountAsync(x => x.UserAccountId == user.Id && x.Completed));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ConcurrentAttendance_StartReusesOneSessionAndPulsesDoNotDoubleCredit()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lms-attendance-{Guid.NewGuid():N}.db");
        try
        {
            await using var fixture = await TestFixture.CreateAsync(path);
            var user = await fixture.DbContext.UserAccounts.SingleAsync(x => x.Email == "william.guest@wlr.com");
            var graph = await fixture.CreateCourseGraphWithEnrollmentAsync(user.Id, "Concurrent attendance");
            var sessionIds = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await using var db = OpenIndependentContext(path);
                return await new CourseActivityService(db).StartAsync(user.Id, graph.CourseId);
            })));
            Assert.Single(sessionIds.Distinct());
            var sessionId = sessionIds[0];
            var session = await fixture.DbContext.CourseActivitySessions.SingleAsync(x => x.Id == sessionId);
            session.LastActivityAtUtc = DateTime.UtcNow.AddSeconds(-65);
            await fixture.DbContext.SaveChangesAsync();

            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await using var db = OpenIndependentContext(path);
                await new CourseActivityService(db).PulseAsync(sessionId, user.Id);
            })));
            await fixture.CourseActivityService.PulseAsync(sessionId, user.Id);
            Assert.Equal(1, session.CreditedMinutes);
            Assert.Equal(1, await fixture.DbContext.CourseActivitySessions.CountAsync());
            await fixture.CourseActivityService.EndAsync(sessionId, user.Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.CourseActivityService.PulseAsync(sessionId, user.Id));
        }
        finally { File.Delete(path); }
    }

    private static ApplicationDbContext OpenIndependentContext(string path) => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False;Default Timeout=5").Options);

    [Fact]
    public async Task ConcurrentUnitExamPass_PreservesOneProgressRow()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lms-unit-exam-{Guid.NewGuid():N}.db");
        try
        {
            await using var fixture = await TestFixture.CreateAsync(path);
            var user = await fixture.DbContext.UserAccounts.SingleAsync(x => x.Email == "william.guest@wlr.com");
            var graph = await fixture.CreateCourseGraphWithEnrollmentAsync(user.Id, "Concurrent unit exam");
            var definition = (await new ModuleCheckpointService(fixture.DbContext).GetCheckpointDefinitionsAsync(graph.CourseId))
                .First(x => !x.IsFinal);
            var answers = definition.Options.Where(x => x.IsCorrect).Select(x => x.Key).ToArray();
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await using var db = OpenIndependentContext(path);
                return await new ModuleCheckpointService(db).SubmitCheckpointAsync(user.Id, graph.CourseId, definition.Key, answers);
            })));
            Assert.All(results, result => Assert.True(result.IsPassed));
            Assert.Equal(1, await fixture.DbContext.ModuleCheckpointProgresses.CountAsync(x =>
                x.UserAccountId == user.Id && x.CourseId == graph.CourseId && x.CheckpointKey == definition.Key && x.Passed));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task LessonCompletion_AuditFailureRollsBackProgressAndAggregate()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lms-rollback-{Guid.NewGuid():N}.db");
        try
        {
            await using var fixture = await TestFixture.CreateAsync(path);
            var user = await fixture.DbContext.UserAccounts.SingleAsync(x => x.Email == "william.guest@wlr.com");
            var graph = await fixture.CreateCourseGraphWithEnrollmentAsync(user.Id, "Rollback progress");
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={path};Pooling=False")
                .AddInterceptors(new RejectAuditSave()).Options);
            var audit = new AuditLogService(db);
            var service = new EnrollmentService(db, audit, new AssessmentService(db, audit), new SchoolProfileService(db, audit));
            await Assert.ThrowsAsync<IOException>(() => service.SetLessonCompletionAsync(user.Id, graph.RequiredLessonIds[0], true));
            await using var verification = OpenIndependentContext(path);
            Assert.Equal(0, await verification.LessonProgresses.CountAsync(x => x.UserAccountId == user.Id));
            Assert.Equal(0m, (await verification.Enrollments.SingleAsync(x => x.Id == graph.EnrollmentId)).ProgressPercent);
        }
        finally { File.Delete(path); }
    }

    private sealed class RejectAuditSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AuditLog>().Any(x => x.State == EntityState.Added))
                throw new IOException("Synthetic audit storage failure.");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task GetLearnerLogsAsync_UsesExamEntitiesAndTerminology()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        var admin = await fixture.DbContext.UserAccounts.FirstAsync(user => user.Role == "Admin");
        var graph = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Exam log course");
        var exam = await fixture.DbContext.CourseAssessments.FirstAsync(candidate => candidate.CourseId == graph.CourseId);
        fixture.DbContext.AssessmentAttempts.Add(new AssessmentAttempt
        {
            CourseAssessmentId = exam.Id,
            UserAccountId = learner.Id,
            ScorePercent = 60,
            Passed = false
        });
        fixture.DbContext.RetakeGrants.Add(new RetakeGrant
        {
            CourseAssessmentId = exam.Id,
            UserAccountId = learner.Id,
            GrantedByAdminId = admin.Id
        });
        await fixture.DbContext.SaveChangesAsync();

        var logs = await fixture.EnrollmentService.GetLearnerLogsAsync(learner.Id);

        var attempt = Assert.Single(logs, item => item.Type == "exam");
        Assert.Equal("Exam attempt: Exam log course", attempt.Title);
        Assert.Contains("Score=60", attempt.Details);
        Assert.Contains(logs, item => item.Type == "retake" && item.Title == "Retake granted: Exam log course");
        Assert.DoesNotContain(logs, item => item.Type == "assessment" || item.Title.Contains("Assessment", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DevelopmentSamples_RequireExplicitOptInAndAllowTestingOtherStates()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        learner.State = "North Carolina";
        var sample = new Course
        {
            Title = "Sample", Slug = DevelopmentCourseCatalog.SlugPrefix + "test",
            State = "Alaska", IsPublished = false, Price = 0
        };
        fixture.DbContext.Courses.Add(sample);
        await fixture.DbContext.SaveChangesAsync();
        Assert.DoesNotContain(await fixture.EnrollmentService.GetAvailableCoursesForLearnerAsync(learner.Id), c => c.Id == sample.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.EnrollmentService.EnrollAsync(learner.Id, sample.Id));
        var enabledService = new EnrollmentService(fixture.DbContext, new AuditLogService(fixture.DbContext),
            fixture.AssessmentService, developmentCatalog: new DevelopmentCatalogOptions { Enabled = true });
        Assert.Contains(await enabledService.GetAvailableCoursesForLearnerAsync(learner.Id), c => c.Id == sample.Id);
        await enabledService.EnrollAsync(learner.Id, sample.Id);
        Assert.True(await enabledService.IsEnrolledAsync(learner.Id, sample.Id));
    }

    [Fact]
    public async Task DevelopmentSampleCompletion_DoesNotIssueCertificate()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        var graph = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Sample");
        var course = await fixture.DbContext.Courses.SingleAsync(c => c.Id == graph.CourseId);
        course.Slug = DevelopmentCourseCatalog.SlugPrefix + "certificate-test";
        var enrollment = await fixture.DbContext.Enrollments.SingleAsync(e => e.Id == graph.EnrollmentId);
        enrollment.CertificationFirstName = "Test";
        enrollment.CertificationLastName = "Learner";
        enrollment.CertificationLicenseNumber = "TEST-123";
        enrollment.CertificationState = "North Carolina";
        enrollment.CertificationNameConfirmed = true;
        await fixture.DbContext.SaveChangesAsync();
        await fixture.PassExamAsync(graph.CourseId, learner.Id);
        await fixture.CompleteAllRequiredLessonsAsync(learner.Id, graph.RequiredLessonIds);
        await fixture.EnrollmentService.ReconcileCompletionAsync(learner.Id, graph.CourseId);
        Assert.True((await fixture.DbContext.Enrollments.SingleAsync(e => e.Id == graph.EnrollmentId)).Completed);
        Assert.Empty(await fixture.DbContext.CompletionCertificates.Where(c => c.CourseId == graph.CourseId).ToListAsync());
        var audit = new AuditLogService(fixture.DbContext);
        var reporting = new ComplianceReportingService(fixture.DbContext, audit, new SchoolProfileService(fixture.DbContext, audit));
        Assert.DoesNotContain(await reporting.GetPendingCourseCompletionReportsAsync(), row => row.EnrollmentId == graph.EnrollmentId);
        var now = DateTime.UtcNow;
        Assert.DoesNotContain(await reporting.GetMonthlySummaryReportAsync(now.Year, now.Month), row => row.CourseId == graph.CourseId);
    }

    [Fact]
    public async Task GetAvailableCoursesForLearnerAsync_ReturnsOnlyMatchingStateAndGeneralCourses()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        learner.State = "North Carolina";

        var northCarolinaCourse = CreatePublishedCourse("North Carolina Offering", "North Carolina");
        var floridaCourse = CreatePublishedCourse("Florida Offering", "Florida");
        var generalCourse = CreatePublishedCourse("General Offering", "General");
        fixture.DbContext.Courses.AddRange(northCarolinaCourse, floridaCourse, generalCourse);
        await fixture.DbContext.SaveChangesAsync();

        var availableCourses = await fixture.EnrollmentService.GetAvailableCoursesForLearnerAsync(learner.Id);

        Assert.Contains(availableCourses, course => course.Id == northCarolinaCourse.Id);
        Assert.Contains(availableCourses, course => course.Id == generalCourse.Id);
        Assert.DoesNotContain(availableCourses, course => course.Id == floridaCourse.Id);
    }

    [Fact]
    public async Task EnrollAsync_RejectsCourseOutsideLearnerState()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        learner.State = "North Carolina";

        var floridaCourse = CreatePublishedCourse("Florida Offering", "Florida");
        fixture.DbContext.Courses.Add(floridaCourse);
        await fixture.DbContext.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.EnrollmentService.EnrollAsync(learner.Id, floridaCourse.Id));

        Assert.Contains("licensing state", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(await fixture.EnrollmentService.IsEnrolledAsync(learner.Id, floridaCourse.Id));
    }

    [Fact]
    public async Task BrokerScopedQueries_ReturnAllActiveLearnersForBrokers()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var brokerOne = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.broker@wlr.com");
        var brokerTwo = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "clara.broker@wlr.com");
        var learnerOne = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        var learnerTwo = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "maya.thompson@wlr.com");

        var courseA = await fixture.CreateCourseGraphWithEnrollmentAsync(learnerOne.Id, "Broker One Course");
        var courseB = await fixture.CreateCourseGraphWithEnrollmentAsync(learnerTwo.Id, "Broker Two Course");

        await fixture.PassExamAsync(courseA.CourseId, learnerOne.Id);
        await fixture.CompleteAllRequiredLessonsAsync(learnerOne.Id, courseA.RequiredLessonIds);

        await fixture.PassExamAsync(courseB.CourseId, learnerTwo.Id);
        await fixture.CompleteAllRequiredLessonsAsync(learnerTwo.Id, courseB.RequiredLessonIds);

        fixture.DbContext.BrokerLearnerAssignments.AddRange(
            new BrokerLearnerAssignment { BrokerUserId = brokerOne.Id, LearnerUserId = learnerOne.Id },
            new BrokerLearnerAssignment { BrokerUserId = brokerOne.Id, LearnerUserId = learnerTwo.Id },
            new BrokerLearnerAssignment { BrokerUserId = brokerTwo.Id, LearnerUserId = learnerOne.Id },
            new BrokerLearnerAssignment { BrokerUserId = brokerTwo.Id, LearnerUserId = learnerTwo.Id });
        await fixture.DbContext.SaveChangesAsync();

        var brokerOneRows = await fixture.EnrollmentService.GetBrokerLearnerRowsAsync(brokerOne.Id);
        var brokerTwoRows = await fixture.EnrollmentService.GetBrokerLearnerRowsAsync(brokerTwo.Id);

        Assert.Contains(brokerOneRows, row => row.LearnerEmail == "william.guest@wlr.com");
        Assert.Contains(brokerOneRows, row => row.LearnerEmail == "maya.thompson@wlr.com");
        Assert.Contains(brokerTwoRows, row => row.LearnerEmail == "william.guest@wlr.com");
        Assert.Contains(brokerTwoRows, row => row.LearnerEmail == "maya.thompson@wlr.com");

        var brokerOneCertificates = await fixture.EnrollmentService.GetCertificateComplianceRowsAsync(brokerOne.Id);
        var brokerTwoCertificates = await fixture.EnrollmentService.GetCertificateComplianceRowsAsync(brokerTwo.Id);

        Assert.Contains(brokerOneCertificates, row => row.LearnerEmail == "william.guest@wlr.com");
        Assert.Contains(brokerOneCertificates, row => row.LearnerEmail == "maya.thompson@wlr.com");
        Assert.Contains(brokerTwoCertificates, row => row.LearnerEmail == "william.guest@wlr.com");
        Assert.Contains(brokerTwoCertificates, row => row.LearnerEmail == "maya.thompson@wlr.com");
    }

    [Fact]
    public async Task EnrollLearnerByBrokerAsync_RequiresAssignment_AndCreatesNotification()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var broker = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.broker@wlr.com");
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");

        await fixture.EnrollmentService.AssignLearnerToBrokerAsync(broker.Id, learner.Id, broker.Id, broker.Email);

        var course = new Course
        {
            Title = "Lifecycle Enrollment Course",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Lifecycle test",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            Price = 0,
            IsPublished = true
        };
        fixture.DbContext.Courses.Add(course);
        await fixture.DbContext.SaveChangesAsync();
        fixture.DbContext.Enrollments.Add(new Enrollment
        {
            UserAccountId = broker.Id,
            CourseId = course.Id,
            EnrollmentSource = "LearnerPurchase",
            ConsentStatus = "NotRequired",
            EnrolledAt = DateTime.UtcNow,
            ProgressPercent = 0,
            Completed = false
        });
        await fixture.DbContext.SaveChangesAsync();

        var success = await fixture.EnrollmentService.EnrollLearnerByBrokerAsync(broker.Id, learner.Id, course.Id, broker.Id, broker.Email);
        Assert.True(success.Succeeded);

        var enrollment = await fixture.DbContext.Enrollments
            .AsNoTracking()
            .SingleOrDefaultAsync(existing => existing.UserAccountId == learner.Id && existing.CourseId == course.Id);
        Assert.NotNull(enrollment);

        var notification = await fixture.DbContext.SystemNotifications
            .AsNoTracking()
            .Where(existing => existing.RecipientUserId == learner.Id && existing.Category == "enrollment")
            .OrderByDescending(existing => existing.CreatedAt)
            .FirstOrDefaultAsync();

        Assert.NotNull(notification);
    }

    [Fact]
    public async Task EnrollLearnerByBrokerAsync_Fails_ForLearnerOwnedEnrollment()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var broker = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.broker@wlr.com");
        var admin = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "admin@wlr.com");
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");

        await fixture.EnrollmentService.AssignLearnerToBrokerAsync(broker.Id, learner.Id, broker.Id, broker.Email);

        var course = new Course
        {
            Title = "Learner Owned Broker Enrollment Check",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Ownership guardrail test",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            Price = 0,
            IsPublished = true
        };
        fixture.DbContext.Courses.Add(course);
        await fixture.DbContext.SaveChangesAsync();
        fixture.DbContext.Enrollments.Add(new Enrollment
        {
            UserAccountId = broker.Id,
            CourseId = course.Id,
            EnrollmentSource = "LearnerPurchase",
            ConsentStatus = "NotRequired",
            EnrolledAt = DateTime.UtcNow,
            ProgressPercent = 0,
            Completed = false
        });
        await fixture.DbContext.SaveChangesAsync();

        var adminEnrollment = await fixture.EnrollmentService.AdminEnrollLearnerAsync(
            learner.Id,
            course.Id,
            admin.Id,
            admin.Email,
            "create learner purchase for ownership test");
        Assert.True(adminEnrollment.Succeeded);

        var brokerResult = await fixture.EnrollmentService.EnrollLearnerByBrokerAsync(
            broker.Id,
            learner.Id,
            course.Id,
            broker.Id,
            broker.Email);

        Assert.False(brokerResult.Succeeded);
        Assert.Contains("student-owned", brokerResult.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BrokerEnrollmentActions_Fail_WhenBrokerHasNotPurchasedCourse()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var broker = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.broker@wlr.com");
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");

        var assignment = await fixture.DbContext.BrokerLearnerAssignments
            .FirstOrDefaultAsync(existing => existing.BrokerUserId == broker.Id && existing.LearnerUserId == learner.Id);
        if (assignment is not null)
        {
            fixture.DbContext.BrokerLearnerAssignments.Remove(assignment);
            await fixture.DbContext.SaveChangesAsync();
        }

        var sourceCourse = new Course
        {
            Title = "Unassigned Source",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Source course",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            Price = 0,
            IsPublished = true
        };

        var targetCourse = new Course
        {
            Title = "Unassigned Target",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Target course",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            Price = 0,
            IsPublished = true
        };

        fixture.DbContext.Courses.AddRange(sourceCourse, targetCourse);
        await fixture.DbContext.SaveChangesAsync();

        var enrollResult = await fixture.EnrollmentService.EnrollLearnerByBrokerAsync(
            broker.Id,
            learner.Id,
            sourceCourse.Id,
            broker.Id,
            broker.Email);

        var unenrollResult = await fixture.EnrollmentService.UnenrollLearnerByBrokerAsync(
            broker.Id,
            learner.Id,
            sourceCourse.Id,
            broker.Id,
            broker.Email);

        var transferResult = await fixture.EnrollmentService.TransferEnrollmentByBrokerAsync(
            broker.Id,
            learner.Id,
            sourceCourse.Id,
            targetCourse.Id,
            broker.Id,
            broker.Email);

        Assert.False(enrollResult.Succeeded);
        Assert.False(unenrollResult.Succeeded);
        Assert.False(transferResult.Succeeded);

        Assert.Contains("not purchased", enrollResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not purchased", unenrollResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not purchased", transferResult.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TransferEnrollmentByBrokerAsync_MovesEnrollmentToTargetCourse()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var broker = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.broker@wlr.com");
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");

        await fixture.EnrollmentService.AssignLearnerToBrokerAsync(broker.Id, learner.Id, broker.Id, broker.Email);

        var fromCourse = new Course
        {
            Title = "Transfer Source",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Source course",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            Price = 0,
            IsPublished = true
        };

        var toCourse = new Course
        {
            Title = "Transfer Target",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Target course",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            Price = 0,
            IsPublished = true
        };

        fixture.DbContext.Courses.AddRange(fromCourse, toCourse);
        await fixture.DbContext.SaveChangesAsync();
        fixture.DbContext.Enrollments.Add(new Enrollment
        {
            UserAccountId = broker.Id,
            CourseId = fromCourse.Id,
            EnrollmentSource = "LearnerPurchase",
            ConsentStatus = "NotRequired",
            EnrolledAt = DateTime.UtcNow,
            ProgressPercent = 0,
            Completed = false
        });
        fixture.DbContext.Enrollments.Add(new Enrollment
        {
            UserAccountId = broker.Id,
            CourseId = toCourse.Id,
            EnrollmentSource = "LearnerPurchase",
            ConsentStatus = "NotRequired",
            EnrolledAt = DateTime.UtcNow,
            ProgressPercent = 0,
            Completed = false
        });
        await fixture.DbContext.SaveChangesAsync();

        var enrolled = await fixture.EnrollmentService.EnrollLearnerByBrokerAsync(broker.Id, learner.Id, fromCourse.Id, broker.Id, broker.Email);
        Assert.True(enrolled.Succeeded);

        var result = await fixture.EnrollmentService.TransferEnrollmentByBrokerAsync(
            broker.Id,
            learner.Id,
            fromCourse.Id,
            toCourse.Id,
            broker.Id,
            broker.Email);

        Assert.True(result.Succeeded);
        Assert.Equal("Enrollment transferred.", result.Message);

        var hasSourceEnrollment = await fixture.DbContext.Enrollments
            .AsNoTracking()
            .AnyAsync(existing => existing.UserAccountId == learner.Id && existing.CourseId == fromCourse.Id);
        var hasTargetEnrollment = await fixture.DbContext.Enrollments
            .AsNoTracking()
            .AnyAsync(existing => existing.UserAccountId == learner.Id && existing.CourseId == toCourse.Id);

        Assert.False(hasSourceEnrollment);
        Assert.True(hasTargetEnrollment);
    }

    [Fact]
    public async Task TransferEnrollmentByBrokerAsync_Fails_ForLearnerOwnedEnrollment()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var broker = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.broker@wlr.com");
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");

        await fixture.EnrollmentService.AssignLearnerToBrokerAsync(broker.Id, learner.Id, broker.Id, broker.Email);

        var sourceSeed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Learner Owned Source");

        var targetCourse = new Course
        {
            Title = "Learner Owned Target",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Target course",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            Price = 0,
            IsPublished = true
        };

        fixture.DbContext.Courses.Add(targetCourse);
        await fixture.DbContext.SaveChangesAsync();
        await fixture.SeedBrokerPurchaseAsync(broker.Id, sourceSeed.CourseId);
        await fixture.SeedBrokerPurchaseAsync(broker.Id, targetCourse.Id);

        var result = await fixture.EnrollmentService.TransferEnrollmentByBrokerAsync(
            broker.Id,
            learner.Id,
            sourceSeed.CourseId,
            targetCourse.Id,
            broker.Id,
            broker.Email);

        Assert.False(result.Succeeded);
        Assert.Contains("not broker enrolled", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnenrollLearnerByBrokerAsync_Fails_ForLearnerOwnedEnrollment()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var broker = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.broker@wlr.com");
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");

        await fixture.EnrollmentService.AssignLearnerToBrokerAsync(broker.Id, learner.Id, broker.Id, broker.Email);

        var sourceSeed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Learner Owned Enrollment");
        await fixture.SeedBrokerPurchaseAsync(broker.Id, sourceSeed.CourseId);

        var result = await fixture.EnrollmentService.UnenrollLearnerByBrokerAsync(
            broker.Id,
            learner.Id,
            sourceSeed.CourseId,
            broker.Id,
            broker.Email);

        Assert.False(result.Succeeded);
        Assert.Contains("not broker enrolled", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AdminEnrollLearnerAsync_CreatesLearnerOwnedEnrollment()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var admin = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "admin@wlr.com");
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");

        var course = new Course
        {
            Title = "Admin Repair Enrollment",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Repair course",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            Price = 0,
            IsPublished = true
        };

        fixture.DbContext.Courses.Add(course);
        await fixture.DbContext.SaveChangesAsync();

        var result = await fixture.EnrollmentService.AdminEnrollLearnerAsync(learner.Id, course.Id, admin.Id, admin.Email, "restore missing purchase");

        Assert.True(result.Succeeded);
        Assert.Equal("Enrollment restored.", result.Message);

        var enrollment = await fixture.DbContext.Enrollments
            .AsNoTracking()
            .SingleAsync(existing => existing.UserAccountId == learner.Id && existing.CourseId == course.Id);

        Assert.Equal("LearnerPurchase", enrollment.EnrollmentSource);
        Assert.Null(enrollment.SponsoredByBrokerUserId);
        Assert.Equal("NotRequired", enrollment.ConsentStatus);
    }

    [Fact]
    public async Task AdminTransferEnrollmentAsync_MovesLearnerOwnedEnrollment()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var admin = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "admin@wlr.com");
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");

        var sourceCourse = new Course
        {
            Title = "Admin Transfer Source",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Source course",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            Price = 0,
            IsPublished = true
        };

        var targetCourse = new Course
        {
            Title = "Admin Transfer Target",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Target course",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            Price = 0,
            IsPublished = true
        };

        fixture.DbContext.Courses.AddRange(sourceCourse, targetCourse);
        await fixture.DbContext.SaveChangesAsync();

        var createResult = await fixture.EnrollmentService.AdminEnrollLearnerAsync(learner.Id, sourceCourse.Id, admin.Id, admin.Email, "create source enrollment");
        Assert.True(createResult.Succeeded);

        var transferResult = await fixture.EnrollmentService.AdminTransferEnrollmentAsync(learner.Id, sourceCourse.Id, targetCourse.Id, admin.Id, admin.Email, "correct wrong course");

        Assert.True(transferResult.Succeeded);
        Assert.Equal("Enrollment transferred.", transferResult.Message);

        var hasSourceEnrollment = await fixture.DbContext.Enrollments
            .AsNoTracking()
            .AnyAsync(existing => existing.UserAccountId == learner.Id && existing.CourseId == sourceCourse.Id);
        var hasTargetEnrollment = await fixture.DbContext.Enrollments
            .AsNoTracking()
            .AnyAsync(existing => existing.UserAccountId == learner.Id && existing.CourseId == targetCourse.Id);

        Assert.False(hasSourceEnrollment);
        Assert.True(hasTargetEnrollment);
    }

    [Fact]
    public async Task TransferEnrollmentByBrokerAsync_Fails_WhenSourceEnrollmentMissing_AndLeavesTargetUnchanged()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var broker = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.broker@wlr.com");
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");

        await fixture.EnrollmentService.AssignLearnerToBrokerAsync(broker.Id, learner.Id, broker.Id, broker.Email);

        var fromCourse = new Course
        {
            Title = "Missing Source",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Missing source course",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            Price = 0,
            IsPublished = true
        };

        var toCourse = new Course
        {
            Title = "Target Without Side Effects",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Target course",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            Price = 0,
            IsPublished = true
        };

        fixture.DbContext.Courses.AddRange(fromCourse, toCourse);
        await fixture.DbContext.SaveChangesAsync();
        await fixture.SeedBrokerPurchaseAsync(broker.Id, fromCourse.Id);
        await fixture.SeedBrokerPurchaseAsync(broker.Id, toCourse.Id);

        var result = await fixture.EnrollmentService.TransferEnrollmentByBrokerAsync(
            broker.Id,
            learner.Id,
            fromCourse.Id,
            toCourse.Id,
            broker.Id,
            broker.Email);

        Assert.False(result.Succeeded);
        Assert.Contains("Transfer source enrollment not found", result.Message, StringComparison.OrdinalIgnoreCase);

        var hasTargetEnrollment = await fixture.DbContext.Enrollments
            .AsNoTracking()
            .AnyAsync(existing => existing.UserAccountId == learner.Id && existing.CourseId == toCourse.Id);

        Assert.False(hasTargetEnrollment);
    }

    [Fact]
    public async Task BrokerEnrollmentActions_Fail_WhenCourseNotPurchasedByBroker()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var broker = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.broker@wlr.com");
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");

        await fixture.EnrollmentService.AssignLearnerToBrokerAsync(broker.Id, learner.Id, broker.Id, broker.Email);

        var course = new Course
        {
            Title = "Unpurchased Broker Course",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Broker purchase guardrail",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            Price = 0,
            IsPublished = true
        };

        fixture.DbContext.Courses.Add(course);
        await fixture.DbContext.SaveChangesAsync();

        var enrollResult = await fixture.EnrollmentService.EnrollLearnerByBrokerAsync(
            broker.Id,
            learner.Id,
            course.Id,
            broker.Id,
            broker.Email);

        Assert.False(enrollResult.Succeeded);
        Assert.Contains("not purchased", enrollResult.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SetLessonCompletionAsync_IssuesAndRevokesCertificateAsProgressChanges()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        var seed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Compliance Basics");

        await fixture.PassExamAsync(seed.CourseId, learner.Id);
        await fixture.EnrollmentService.SetLessonCompletionAsync(learner.Id, seed.RequiredLessonIds[0], true);
        await fixture.EnrollmentService.SetLessonCompletionAsync(learner.Id, seed.RequiredLessonIds[1], true);

        var issuedCertificate = await fixture.DbContext.CompletionCertificates
            .AsNoTracking()
            .SingleOrDefaultAsync(certificate => certificate.EnrollmentId == seed.EnrollmentId);

        Assert.NotNull(issuedCertificate);
        Assert.False(issuedCertificate!.IsRevoked);
        Assert.True(issuedCertificate.ExpiresAt > issuedCertificate.IssuedAt);
        Assert.Equal(64, issuedCertificate.VerificationCode.Length);

        await fixture.EnrollmentService.SetLessonCompletionAsync(learner.Id, seed.RequiredLessonIds[0], false);

        var revokedCertificate = await fixture.DbContext.CompletionCertificates
            .AsNoTracking()
            .SingleAsync(certificate => certificate.EnrollmentId == seed.EnrollmentId);

        Assert.True(revokedCertificate.IsRevoked);
        Assert.NotNull(revokedCertificate.RevokedAt);

        var enrollment = await fixture.DbContext.Enrollments
            .AsNoTracking()
            .SingleAsync(existing => existing.Id == seed.EnrollmentId);

        Assert.False(enrollment.Completed);
        Assert.True(enrollment.ProgressPercent < 100m);
    }

    [Fact]
    public async Task GetCertificateComplianceSummaryAsync_ReturnsAccurateStatusCounts()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");

        var activeSeed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Active Certificate Course");
        await fixture.PassExamAsync(activeSeed.CourseId, learner.Id);
        await fixture.CompleteAllRequiredLessonsAsync(learner.Id, activeSeed.RequiredLessonIds);

        var expiredSeed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Expired Certificate Course");
        await fixture.PassExamAsync(expiredSeed.CourseId, learner.Id);
        await fixture.CompleteAllRequiredLessonsAsync(learner.Id, expiredSeed.RequiredLessonIds);

        var revokedSeed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Revoked Certificate Course");
        await fixture.PassExamAsync(revokedSeed.CourseId, learner.Id);
        await fixture.CompleteAllRequiredLessonsAsync(learner.Id, revokedSeed.RequiredLessonIds);

        var activeCertificate = await fixture.DbContext.CompletionCertificates.SingleAsync(certificate => certificate.EnrollmentId == activeSeed.EnrollmentId);
        activeCertificate.ExpiresAt = DateTime.UtcNow.AddDays(120);

        var expiredCertificate = await fixture.DbContext.CompletionCertificates.SingleAsync(certificate => certificate.EnrollmentId == expiredSeed.EnrollmentId);
        expiredCertificate.ExpiresAt = DateTime.UtcNow.AddDays(-2);

        var revokedCertificate = await fixture.DbContext.CompletionCertificates.SingleAsync(certificate => certificate.EnrollmentId == revokedSeed.EnrollmentId);
        revokedCertificate.IsRevoked = true;
        revokedCertificate.RevokedAt = DateTime.UtcNow;
        revokedCertificate.RevocationReason = "Manual compliance rollback";

        await fixture.DbContext.SaveChangesAsync();

        var summary = await fixture.EnrollmentService.GetCertificateComplianceSummaryAsync();
        var rows = await fixture.EnrollmentService.GetCertificateComplianceRowsAsync();

        Assert.Equal(3, summary.TotalCertificates);
        Assert.Equal(1, summary.ActiveCertificates);
        Assert.Equal(0, summary.ExpiringSoonCertificates);
        Assert.Equal(1, summary.ExpiredCertificates);
        Assert.Equal(1, summary.RevokedCertificates);

        Assert.Equal(3, rows.Count);
        Assert.Contains(rows, row => row.Status == "Active");
        Assert.Contains(rows, row => row.Status == "Expired");
        Assert.Contains(rows, row => row.Status == "Revoked");
    }

    [Fact]
    public async Task RenewCertificateAsync_ClearsRevocationAndRotatesVerificationCode()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        var admin = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "admin@wlr.com");
        var seed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Renewal Course");

        await fixture.PassExamAsync(seed.CourseId, learner.Id);
        await fixture.CompleteAllRequiredLessonsAsync(learner.Id, seed.RequiredLessonIds);

        var certificate = await fixture.DbContext.CompletionCertificates.SingleAsync(existing => existing.EnrollmentId == seed.EnrollmentId);
        var originalVerification = certificate.VerificationCode;

        certificate.IsRevoked = true;
        certificate.RevokedAt = DateTime.UtcNow;
        certificate.RevocationReason = "Manual hold";
        certificate.ExpiresAt = DateTime.UtcNow.AddDays(-1);
        await fixture.DbContext.SaveChangesAsync();

        var renewed = await fixture.EnrollmentService.RenewCertificateAsync(certificate.Id, admin.Id, admin.Email);
        Assert.True(renewed);

        var refreshed = await fixture.DbContext.CompletionCertificates.AsNoTracking().SingleAsync(existing => existing.Id == certificate.Id);
        Assert.False(refreshed.IsRevoked);
        Assert.Null(refreshed.RevokedAt);
        Assert.Null(refreshed.RevocationReason);
        Assert.True(refreshed.ExpiresAt > DateTime.UtcNow);
        Assert.NotEqual(originalVerification, refreshed.VerificationCode);
    }

    [Fact]
    public async Task GenerateCertificatePdfAsync_RespectsAccessControl()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        var instructor = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "jordan.lee@wlr.com");
        var seed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "PDF Access Course");

        await fixture.PassExamAsync(seed.CourseId, learner.Id);
        await fixture.CompleteAllRequiredLessonsAsync(learner.Id, seed.RequiredLessonIds);

        var certificate = await fixture.DbContext.CompletionCertificates.AsNoTracking().SingleAsync(existing => existing.EnrollmentId == seed.EnrollmentId);

        var learnerPdf = await fixture.EnrollmentService.GenerateCertificatePdfAsync(certificate.Id, learner.Id, isPrivileged: false);
        Assert.NotNull(learnerPdf);
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(learnerPdf!));

        var unauthorizedPdf = await fixture.EnrollmentService.GenerateCertificatePdfAsync(certificate.Id, instructor.Id, isPrivileged: false);
        Assert.Null(unauthorizedPdf);
    }

    [Fact]
    public async Task GetCertificateDownloadPayloadAsync_UsesLegalNameAndRegulatedCompletionFields()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        var instructor = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "jordan.lee@wlr.com");
        learner.LegalName = "Learner Legal Name";
        instructor.LegalName = "Instructor Legal Name";
        var seed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Regulated Certificate Course");
        var course = await fixture.DbContext.Courses.SingleAsync(existing => existing.Id == seed.CourseId);
        course.ComplianceType = CourseComplianceTypes.Prelicensing;
        course.DeliveryMethod = CourseDeliveryMethods.DistanceEducation;
        course.CommissionCourseNumber = "NC-PRE-75";
        course.CreditHours = 75;
        course.OwnerInstructorId = instructor.Id;
        var enrollment = await fixture.DbContext.Enrollments.SingleAsync(existing => existing.Id == seed.EnrollmentId);
        var completedAtUtc = enrollment.AccessGrantedAtUtc.AddDays(2);
        var certificate = new CompletionCertificate
        {
            UserAccountId = learner.Id,
            CourseId = course.Id,
            EnrollmentId = enrollment.Id,
            CertificateNumber = "CERT-REGULATED-TEST",
            VerificationCode = "REGULATEDTESTCODE",
            CompletedAtUtc = completedAtUtc,
            IssuedAt = completedAtUtc,
            ExpiresAt = completedAtUtc.AddYears(1),
            InstructorName = instructor.LegalName,
            EducationDirectorName = "William Aponte",
            CommissionCourseNumber = course.CommissionCourseNumber,
            CreditHours = course.CreditHours
        };
        fixture.DbContext.CompletionCertificates.Add(certificate);
        await fixture.DbContext.SaveChangesAsync();

        var payload = await fixture.EnrollmentService.GetCertificateDownloadPayloadAsync(certificate.Id, learner.Id, isPrivileged: false);

        Assert.NotNull(payload);
        Assert.Equal("Learner Legal Name", payload!.LearnerName);
        Assert.Equal("Instructor Legal Name", payload.InstructorName);
        Assert.Equal("William Aponte", payload.EducationDirectorName);
        Assert.Equal("NC-PRE-75", payload.CommissionCourseNumber);
        Assert.Equal(75, payload.CreditHours);
        Assert.Equal(CourseComplianceTypes.Prelicensing, payload.ComplianceType);
        Assert.True(payload.CompletedAtUtc >= payload.CourseStartDateUtc);
    }

    [Fact]
    public async Task SetLessonCompletionAsync_DoesNotIssueCertificateBeforeCompletionOrExamPass()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        var seed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Exam Gate Course");

        await fixture.EnrollmentService.SetLessonCompletionAsync(learner.Id, seed.RequiredLessonIds[0], true);

        var beforePass = await fixture.DbContext.CompletionCertificates
            .AsNoTracking()
            .SingleOrDefaultAsync(certificate => certificate.EnrollmentId == seed.EnrollmentId);

        Assert.Null(beforePass);

        await fixture.PassExamAsync(seed.CourseId, learner.Id);

        var afterPassBeforeCompletion = await fixture.DbContext.CompletionCertificates
            .AsNoTracking()
            .SingleOrDefaultAsync(certificate => certificate.EnrollmentId == seed.EnrollmentId);

        Assert.Null(afterPassBeforeCompletion);

        await fixture.EnrollmentService.SetLessonCompletionAsync(learner.Id, seed.RequiredLessonIds[1], true);

        var afterPass = await fixture.DbContext.CompletionCertificates
            .AsNoTracking()
            .SingleOrDefaultAsync(certificate => certificate.EnrollmentId == seed.EnrollmentId);

        Assert.NotNull(afterPass);
        Assert.False(afterPass!.IsRevoked);
    }

    [Fact]
    public async Task EnsureCertificateStateAsync_RequiresAttendanceMinutes_ForInPersonCourses()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");

        var course = new Course
        {
            Title = "In-Person Attendance Course",
            Slug = Guid.NewGuid().ToString("N"),
            Description = "Test",
            Level = "Beginner",
            DurationHours = 1,
            CreditHours = 1,
            DeliveryMethod = CourseDeliveryMethods.InPerson,
            RequiredInstructionalMinutes = 60,
            MinimumAttendancePercent = 80,
            Price = 0,
            IsPublished = true
        };
        fixture.DbContext.Courses.Add(course);

        var unit = new Module { Course = course, Title = "Unit 1", OrderIndex = 1 };
        fixture.DbContext.Modules.Add(unit);
        var lesson = new Lesson { Module = unit, Title = "Lesson A", ContentType = "Text", TextContent = "A", DurationMinutes = 10, OrderIndex = 1, IsRequired = true };
        fixture.DbContext.Lessons.Add(lesson);

        var enrollment = new Enrollment
        {
            UserAccountId = learner.Id,
            Course = course,
            EnrollmentSource = "LearnerPurchase",
            ConsentStatus = "NotRequired",
            ProgressPercent = 0,
            Completed = false,
            EnrolledAt = DateTime.UtcNow
        };
        fixture.DbContext.Enrollments.Add(enrollment);
        await fixture.DbContext.SaveChangesAsync();
        await fixture.AssessmentService.EnsureDefaultExamForCourseAsync(course.Id);

        await fixture.PassExamAsync(course.Id, learner.Id);
        await fixture.EnrollmentService.SetLessonCompletionAsync(learner.Id, lesson.Id, true);

        var beforeAttendance = await fixture.DbContext.CompletionCertificates
            .AsNoTracking()
            .SingleOrDefaultAsync(certificate => certificate.EnrollmentId == enrollment.Id);
        Assert.Null(beforeAttendance);

        var sessionId = await fixture.CourseActivityService.StartAsync(learner.Id, course.Id);
        var activitySession = await fixture.DbContext.CourseActivitySessions.SingleAsync(existing => existing.Id == sessionId);
        activitySession.CreditedMinutes = 60;
        await fixture.DbContext.SaveChangesAsync();

        await fixture.EnrollmentService.ReconcileCompletionAsync(learner.Id, course.Id);

        var afterAttendance = await fixture.DbContext.CompletionCertificates
            .AsNoTracking()
            .SingleOrDefaultAsync(certificate => certificate.EnrollmentId == enrollment.Id);
        Assert.NotNull(afterAttendance);
    }

    [Fact]
    public async Task ReconcileCompletionAsync_AfterExamPass_UsesPersistedLessonProgressAndIssuesCertificate()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        var seed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Reconciled Completion Course");

        await fixture.CompleteAllRequiredLessonsAsync(learner.Id, seed.RequiredLessonIds);

        var staleEnrollment = await fixture.DbContext.Enrollments.SingleAsync(existing => existing.Id == seed.EnrollmentId);
        staleEnrollment.ProgressPercent = 35m;
        staleEnrollment.Completed = false;
        staleEnrollment.CompletedAtUtc = null;
        await fixture.DbContext.SaveChangesAsync();

        await fixture.PassExamAsync(seed.CourseId, learner.Id);
        await fixture.EnrollmentService.ReconcileCompletionAsync(learner.Id, seed.CourseId);

        var enrollment = await fixture.DbContext.Enrollments
            .AsNoTracking()
            .SingleAsync(existing => existing.Id == seed.EnrollmentId);
        var certificate = await fixture.DbContext.CompletionCertificates
            .AsNoTracking()
            .SingleOrDefaultAsync(existing => existing.EnrollmentId == seed.EnrollmentId);

        Assert.Equal(100m, enrollment.ProgressPercent);
        Assert.True(enrollment.Completed);
        Assert.NotNull(enrollment.CompletedAtUtc);
        Assert.NotNull(certificate);
        Assert.False(certificate!.IsRevoked);
        Assert.Equal(enrollment.CompletedAtUtc, certificate.CompletedAtUtc);

        var originalCompletedAtUtc = enrollment.CompletedAtUtc;
        await fixture.EnrollmentService.ReconcileCompletionAsync(learner.Id, seed.CourseId);

        var reconciledAgain = await fixture.DbContext.Enrollments
            .AsNoTracking()
            .SingleAsync(existing => existing.Id == seed.EnrollmentId);

        Assert.Equal(originalCompletedAtUtc, reconciledAgain.CompletedAtUtc);
        Assert.Single(await fixture.DbContext.CompletionCertificates
            .AsNoTracking()
            .Where(existing => existing.EnrollmentId == seed.EnrollmentId)
            .ToListAsync());
    }

    [Fact]
    public async Task Certification_PrelicensingIssuesWithoutLicenseOrCommissionRecord_OnlyAfterNameConfirmation()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        var seed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Prelicensing identity");
        var course = await fixture.DbContext.Courses.FindAsync(seed.CourseId);
        course!.ComplianceType = CourseComplianceTypes.Prelicensing;
        course.State = "Florida";
        await fixture.DbContext.SaveChangesAsync();
        await fixture.CompleteAllRequiredLessonsAsync(learner.Id, seed.RequiredLessonIds);
        await fixture.PassExamAsync(seed.CourseId, learner.Id);
        await fixture.EnrollmentService.ReconcileCompletionAsync(learner.Id, seed.CourseId);
        Assert.Empty(await fixture.DbContext.CompletionCertificates.ToListAsync());
        Assert.False(await fixture.EnrollmentService.SubmitCertificationIdentityAsync(
            learner.Id, seed.CourseId, "Taylor", "Student", "", "", false));
        Assert.True(await fixture.EnrollmentService.SubmitCertificationIdentityAsync(
            learner.Id, seed.CourseId, " Taylor Middle ", " Student ", "UNUSED-LICENSE", "Wrong state", true));
        fixture.DbContext.ChangeTracker.Clear();
        var snapshot = await fixture.DbContext.Enrollments.SingleAsync(item => item.Id == seed.EnrollmentId);
        var certificate = await fixture.DbContext.CompletionCertificates.SingleAsync();
        Assert.Equal("Taylor Middle", certificate.CertificationFirstName);
        Assert.Equal("Florida", certificate.CertificationState);
        Assert.Equal("", certificate.CertificationLicenseNumber);
        Assert.Equal("PrelicensingStudent", certificate.CertificationIdentitySource);
        Assert.Equal("", snapshot.CertificationLicenseNumber);
        Assert.Empty(await fixture.DbContext.UserRegulatoryLicenseLinks.ToListAsync());
        await Assert.ThrowsAsync<CertificationDetailsException>(() => fixture.EnrollmentService.SubmitCertificationIdentityAsync(
            learner.Id, seed.CourseId, "Changed", "Name", "", "", true));
        Assert.Equal("Taylor Middle", (await fixture.DbContext.CompletionCertificates.SingleAsync()).CertificationFirstName);
    }

    [Fact]
    public async Task Certification_StaleCompletionFlag_DoesNotSaveIdentityOrIssueCertificate()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        var seed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Incomplete certificate");
        var course = await fixture.DbContext.Courses.FindAsync(seed.CourseId);
        course!.ComplianceType = CourseComplianceTypes.Prelicensing;
        course.State = "Florida";
        var enrollment = await fixture.DbContext.Enrollments.FindAsync(seed.EnrollmentId);
        enrollment!.Completed = true;
        await fixture.DbContext.SaveChangesAsync();
        await fixture.PassExamAsync(seed.CourseId, learner.Id);

        await Assert.ThrowsAsync<CertificationDetailsException>(() => fixture.EnrollmentService.SubmitCertificationIdentityAsync(
            learner.Id, seed.CourseId, "Taylor", "Student", "", "", true));

        fixture.DbContext.ChangeTracker.Clear();
        var saved = await fixture.DbContext.Enrollments.FindAsync(seed.EnrollmentId);
        Assert.False(saved!.CertificationNameConfirmed);
        Assert.Null(saved.CertificationFirstName);
        Assert.Empty(await fixture.DbContext.CompletionCertificates.ToListAsync());
    }

    [Theory]
    [InlineData(CourseComplianceTypes.ContinuingEducation)]
    [InlineData(CourseComplianceTypes.Postlicensing)]
    public async Task Certification_LicenseesRequireOwnedConfirmedRecord_AndUseServerLicenseDetails(string complianceType)
    {
        await using var fixture = await TestFixture.CreateAsync();
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        learner.EmailVerifiedAtUtc = DateTime.UtcNow;
        var seed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Licensee certificate");
        var course = await fixture.DbContext.Courses.FindAsync(seed.CourseId);
        course!.ComplianceType = complianceType;
        course.State = "Florida";
        var snapshot = new RegulatoryDataSnapshot { State = "Florida", Status = RegulatorySnapshotStatuses.Approved };
        var license = new RegulatoryLicensee
        {
            SnapshotId = snapshot.Id, State = "Florida", Name = "Synthetic Licensee",
            LicenseNumber = "SYNTHETIC-123", LicenseType = "Broker"
        };
        var request = new RosterAccountRequest
        {
            UserAccountId = learner.Id, RegulatoryLicenseeId = license.Id, Status = "Confirmed"
        };
        fixture.DbContext.RegulatoryDataSnapshots.Add(snapshot);
        fixture.DbContext.RegulatoryLicensees.Add(license);
        fixture.DbContext.RosterAccountRequests.Add(request);
        await fixture.DbContext.SaveChangesAsync();
        await fixture.CompleteAllRequiredLessonsAsync(learner.Id, seed.RequiredLessonIds);
        await fixture.PassExamAsync(seed.CourseId, learner.Id);
        await fixture.EnrollmentService.ReconcileCompletionAsync(learner.Id, seed.CourseId);
        Assert.Empty(await fixture.DbContext.CompletionCertificates.ToListAsync());
        await Assert.ThrowsAsync<CertificationDetailsException>(() => fixture.EnrollmentService.SubmitCertificationIdentityAsync(
            learner.Id, seed.CourseId, "Taylor", "Student", "manual-bypass", "Florida", true));
        foreach (var invalid in new[] { "other-owner", "wrong-state", "pending", "rejected", "unverified", "restricted" })
        {
            var originalOwner = request.UserAccountId;
            if (invalid == "other-owner")
                request.UserAccountId = (await fixture.DbContext.UserAccounts.FirstAsync(user => user.Role == "Admin")).Id;
            if (invalid == "wrong-state") license.State = "Texas";
            if (invalid is "pending" or "rejected") request.Status = invalid == "pending" ? "Pending" : "Rejected";
            if (invalid == "unverified") learner.EmailVerifiedAtUtc = null;
            if (invalid == "restricted") license.IsRestricted = true;
            await fixture.DbContext.SaveChangesAsync();
            await Assert.ThrowsAsync<CertificationDetailsException>(() => fixture.EnrollmentService.SubmitCertificationIdentityAsync(
                learner.Id, seed.CourseId, "Taylor", "Student", "manual-bypass", "Florida", true, request.Id));
            request.UserAccountId = originalOwner;
            request.Status = "Confirmed";
            license.State = "Florida";
            license.IsRestricted = false;
            learner.EmailVerifiedAtUtc = DateTime.UtcNow;
            await fixture.DbContext.SaveChangesAsync();
        }
        Assert.True(await fixture.EnrollmentService.SubmitCertificationIdentityAsync(
            learner.Id, seed.CourseId, " Taylor ", " Student ", "TAMPERED", "Texas", true, request.Id,
            printedName: "Licensee, Taylor"));
        fixture.DbContext.ChangeTracker.Clear();
        var certificate = await fixture.DbContext.CompletionCertificates.SingleAsync();
        Assert.Equal("SYNTHETIC-123", certificate.CertificationLicenseNumber);
        Assert.Equal("Florida", certificate.CertificationState);
        Assert.Equal("StudentConfirmedRoster", certificate.CertificationIdentitySource);
        Assert.Equal("Taylor", certificate.CertificationFirstName);
        Assert.Equal("Licensee, Taylor", certificate.CertificationPrintedName);
        var payload = await fixture.EnrollmentService.GetCertificateDownloadPayloadAsync(certificate.Id, learner.Id, isPrivileged: false);
        Assert.Equal("Licensee, Taylor", payload!.LearnerName);
        Assert.Empty(await fixture.DbContext.UserRegulatoryLicenseLinks.ToListAsync());
    }

    [Fact]
    public async Task Certification_DoesNotAcceptIdentityBeforeRequiredExamPass()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var learner = await fixture.DbContext.UserAccounts.SingleAsync(user => user.Email == "william.guest@wlr.com");
        var seed = await fixture.CreateCourseGraphWithEnrollmentAsync(learner.Id, "Exam still required");
        var course = await fixture.DbContext.Courses.FindAsync(seed.CourseId);
        course!.ComplianceType = CourseComplianceTypes.Prelicensing;
        course.State = "Florida";
        await fixture.DbContext.SaveChangesAsync();
        await fixture.CompleteAllRequiredLessonsAsync(learner.Id, seed.RequiredLessonIds);
        await Assert.ThrowsAsync<CertificationDetailsException>(() => fixture.EnrollmentService.SubmitCertificationIdentityAsync(
            learner.Id, seed.CourseId, "Taylor", "Student", "", "", true));
        Assert.Empty(await fixture.DbContext.CompletionCertificates.ToListAsync());
        Assert.False((await fixture.DbContext.Enrollments.SingleAsync(item => item.Id == seed.EnrollmentId)).CertificationNameConfirmed);
    }

    private static Course CreatePublishedCourse(string title, string state) => new()
    {
        Title = title,
        Slug = Guid.NewGuid().ToString("N"),
        Description = "State-aware offering test course",
        Level = "Beginner",
        DurationHours = 1,
        CreditHours = 1,
        Price = 0,
        State = state,
        IsPublished = true
    };

    private sealed class TestFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        public ApplicationDbContext DbContext { get; }
        public IEnrollmentService EnrollmentService { get; }
        public IAssessmentService AssessmentService { get; }
        public ICourseActivityService CourseActivityService { get; }

        private TestFixture(SqliteConnection connection, ApplicationDbContext dbContext, IEnrollmentService enrollmentService, IAssessmentService examService, ICourseActivityService courseActivityService)
        {
            _connection = connection;
            DbContext = dbContext;
            EnrollmentService = enrollmentService;
            AssessmentService = examService;
            CourseActivityService = courseActivityService;
        }

        public static async Task<TestFixture> CreateAsync(string? databaseFile = null)
        {
            var connection = new SqliteConnection(databaseFile is null ? "DataSource=:memory:"
                : $"Data Source={databaseFile};Pooling=False;Default Timeout=5");
            await connection.OpenAsync();

            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection)
                .Options;

            var dbContext = new ApplicationDbContext(options);
            await dbContext.Database.EnsureCreatedAsync();

            var auditLogService = new AuditLogService(dbContext);
            var userAccountService = new UserAccountService(dbContext, auditLogService);
            await userAccountService.EnsureSeedUsersAsync();

            var examService = new AssessmentService(dbContext, auditLogService);
            var courseActivityService = new CourseActivityService(dbContext);
            var enrollmentService = new EnrollmentService(dbContext, auditLogService, examService, new SchoolProfileService(dbContext, auditLogService), courseActivityService);
            return new TestFixture(connection, dbContext, enrollmentService, examService, courseActivityService);
        }

        public async Task<(Guid CourseId, Guid EnrollmentId, List<Guid> RequiredLessonIds)> CreateCourseGraphWithEnrollmentAsync(Guid learnerId, string title)
        {
            var course = new Course
            {
                Title = title,
                Slug = Guid.NewGuid().ToString("N"),
                Description = "Test course",
                Level = "Beginner",
                DurationHours = 2,
                CreditHours = 2,
                Price = 0,
                IsPublished = true
            };

            DbContext.Courses.Add(course);

            var unit = new Module
            {
                Course = course,
                Title = "Unit 1",
                OrderIndex = 1
            };

            DbContext.Modules.Add(unit);

            var lessonA = new Lesson
            {
                Module = unit,
                Title = "Lesson A",
                ContentType = "Text",
                TextContent = "A",
                DurationMinutes = 10,
                OrderIndex = 1,
                IsRequired = true
            };

            var lessonB = new Lesson
            {
                Module = unit,
                Title = "Lesson B",
                ContentType = "Text",
                TextContent = "B",
                DurationMinutes = 10,
                OrderIndex = 2,
                IsRequired = true
            };

            DbContext.Lessons.AddRange(lessonA, lessonB);

            var enrollment = new Enrollment
            {
                UserAccountId = learnerId,
                Course = course,
                EnrollmentSource = "LearnerPurchase",
                ConsentStatus = "NotRequired",
                ProgressPercent = 0,
                Completed = false,
                EnrolledAt = DateTime.UtcNow
            };

            DbContext.Enrollments.Add(enrollment);
            await DbContext.SaveChangesAsync();

            await AssessmentService.EnsureDefaultExamForCourseAsync(course.Id);

            return (course.Id, enrollment.Id, [lessonA.Id, lessonB.Id]);
        }

        public async Task SeedBrokerPurchaseAsync(Guid brokerUserId, Guid courseId)
        {
            var exists = await DbContext.Enrollments
                .AsNoTracking()
                .AnyAsync(existing =>
                    existing.UserAccountId == brokerUserId &&
                    existing.CourseId == courseId &&
                    existing.EnrollmentSource == "LearnerPurchase");

            if (exists)
            {
                return;
            }

            DbContext.Enrollments.Add(new Enrollment
            {
                UserAccountId = brokerUserId,
                CourseId = courseId,
                EnrollmentSource = "LearnerPurchase",
                ConsentStatus = "NotRequired",
                SponsoredByBrokerUserId = null,
                EnrolledAt = DateTime.UtcNow,
                ProgressPercent = 0,
                Completed = false
            });

            await DbContext.SaveChangesAsync();
        }

        public async Task CompleteAllRequiredLessonsAsync(Guid learnerId, List<Guid> lessonIds)
        {
            foreach (var lessonId in lessonIds)
            {
                await EnrollmentService.SetLessonCompletionAsync(learnerId, lessonId, true);
            }
        }

        public async Task PassExamAsync(Guid courseId, Guid learnerId)
        {
            await AssessmentService.EnsureDefaultExamForCourseAsync(courseId);

            var exam = await DbContext.CourseAssessments
                .Include(existing => existing.Questions)
                .FirstAsync(existing => existing.CourseId == courseId && existing.IsRequired);

            var answers = exam.Questions.ToDictionary(question => question.Id, question => question.CorrectOption);
            await AssessmentService.SubmitAttemptAsync(courseId, learnerId, answers);
        }

        public async ValueTask DisposeAsync()
        {
            await DbContext.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
