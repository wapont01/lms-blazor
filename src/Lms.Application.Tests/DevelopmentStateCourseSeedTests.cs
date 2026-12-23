using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests;

public sealed class DevelopmentStateCourseSeedTests
{
    [Fact]
    public async Task Seed_CopiesStructureAcrossFiftyStatesWithoutProgressAndIsIdempotent()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var source = new Course
        {
            Title = "Sample source", State = "Florida", Slug = "source", IsPublished = true,
            IsArchived = true, Price = 25, CommissionCourseNumber = "FL-123",
            ReviewStatus = CourseReviewStatuses.Approved,
            Modules = [new Module { Title = "Unit", Lessons = [new Lesson { Title = "Lesson", TextContent = "Content", DurationMinutes = 5 }] }]
        };
        var unit = source.Modules.Single();
        source.Assessments.Add(new CourseAssessment
        {
            ModuleId = unit.Id, Title = "Exam", ContentVersion = 3,
            Questions = [new AssessmentQuestion { Prompt = "Question", OptionA = "A", OptionB = "B", OptionC = "C", OptionD = "D", CorrectOption = "B" }]
        });
        db.Courses.Add(source);
        db.CourseCheckpointDefinitions.Add(new CourseCheckpointDefinition
        {
            CourseId = source.Id, ModuleId = unit.Id, LessonId = unit.Lessons.Single().Id,
            Key = "gate", Prompt = "Gate", Options = [new CourseCheckpointOption { Key = "yes", Label = "Yes", IsCorrect = true }]
        });
        await db.SaveChangesAsync();

        Assert.Equal(49, await DevelopmentStateCourseSeed.SeedAsync(db));
        Assert.Equal(0, await DevelopmentStateCourseSeed.SeedAsync(db));
        var copies = await db.Courses.AsNoTracking().Where(c => c.Id != source.Id)
            .Include(c => c.Modules).ThenInclude(u => u.Lessons)
            .Include(c => c.Assessments).ThenInclude(assessment => assessment.Questions).AsSplitQuery().ToListAsync();
        Assert.Equal(50, copies.Select(c => c.State).Append(source.State).Distinct().Count());
        Assert.All(copies, copy =>
        {
            Assert.True(copy.IsDevelopmentSample);
            Assert.False(copy.IsPublished);
            Assert.False(copy.IsArchived);
            Assert.Equal(CourseReviewStatuses.Draft, copy.ReviewStatus);
            Assert.Null(copy.CommissionCourseNumber);
            Assert.Equal(0, copy.Price);
            var copiedUnit = Assert.Single(copy.Modules);
            Assert.NotEqual(unit.Id, copiedUnit.Id);
            Assert.Equal("Content", Assert.Single(copiedUnit.Lessons).TextContent);
            var exam = Assert.Single(copy.Assessments);
            Assert.Equal(copiedUnit.Id, exam.ModuleId);
            Assert.Equal(3, exam.ContentVersion);
            Assert.Equal("B", Assert.Single(exam.Questions).CorrectOption);
        });
        Assert.Equal(50, await db.CourseCheckpointDefinitions.CountAsync());
        Assert.Empty(await db.AssessmentAttempts.ToListAsync());
        Assert.Empty(await db.Enrollments.ToListAsync());
        Assert.Empty(await db.CompletionCertificates.ToListAsync());
        var original = await db.Courses.AsNoTracking().SingleAsync(c => c.Id == source.Id);
        Assert.True(original.IsArchived);
        Assert.Equal("FL-123", original.CommissionCourseNumber);
        var courseService = new CourseService(db);
        Assert.Empty(await courseService.GetPublishedCoursesAsync());
        Assert.NotNull(await courseService.GetByIdAsync(copies[0].Id));
    }
}
