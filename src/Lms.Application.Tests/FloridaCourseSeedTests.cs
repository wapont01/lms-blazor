using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests;

public sealed class FloridaCourseSeedTests
{
    private static readonly Guid FloridaCourseId = Guid.Parse("f1a6e7d8-c9b0-4a12-8e34-56789abcdef0");

    [Fact]
    public async Task SeedAsync_LeavesOnlyTheRealFloridaCoreLawCourse()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();

        await new UserAccountService(dbContext, new AuditLogService(dbContext)).EnsureSeedUsersAsync();
        await CourseSeed.SeedAsync(dbContext);
        await CourseSeed.SeedEnrollmentsAsync(dbContext);
        await CourseSeed.SeedAsync(dbContext);
        await CourseSeed.SeedEnrollmentsAsync(dbContext);

        var courses = await dbContext.Courses.AsNoTracking().ToListAsync();
        var course = Assert.Single(courses);
        var assessments = await dbContext.CourseAssessments
            .AsNoTracking()
            .Include(existing => existing.Questions)
            .Where(existing => existing.CourseId == FloridaCourseId)
            .ToListAsync();

        Assert.Equal(FloridaCourseId, course.Id);
        Assert.Equal("Florida Core Law", course.Title);
        Assert.Equal("Florida", course.State);
        Assert.Equal(CourseComplianceTypes.ContinuingEducation, course.ComplianceType);
        Assert.Equal(ContinuingEducationTypes.CoreLaw, course.ContinuingEducationType);
        Assert.Equal(3, course.DurationHours);
        Assert.Equal(3, course.CreditHours);
        Assert.Equal(180, course.RequiredInstructionalMinutes);
        Assert.False(course.IsPublished);
        Assert.Equal(CourseReviewStatuses.Draft, course.ReviewStatus);
        Assert.Equal(5, await dbContext.Modules.CountAsync(module => module.CourseId == FloridaCourseId));
        Assert.Equal(5, assessments.Count);
        Assert.Equal(4, assessments.Count(assessment => assessment.ModuleId.HasValue));
        Assert.Equal(15, assessments.Single(assessment => assessment.ModuleId is null).Questions.Count);
        Assert.Empty(await dbContext.Enrollments.ToListAsync());
    }
}
