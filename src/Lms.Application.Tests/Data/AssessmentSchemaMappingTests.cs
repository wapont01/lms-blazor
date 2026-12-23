using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace Lms.Application.Tests.Data;

public class AssessmentSchemaMappingTests
{
    [Fact]
    public void RefactoredEntities_MapToExistingAssessmentTablesAndColumns()
    {
        using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite("Data Source=:memory:")
                .Options);

        AssertTable<CourseAssessment>(db, "CourseExams");
        AssertColumn<CourseAssessment>(db, "ModuleId", "UnitId");
        AssertTable<AssessmentQuestion>(db, "ExamQuestions");
        AssertColumn<AssessmentQuestion>(db, "CourseAssessmentId", "CourseExamId");
        AssertTable<AssessmentAttempt>(db, "ExamAttempts");
        AssertColumn<AssessmentAttempt>(db, "CourseAssessmentId", "CourseExamId");
        AssertColumn<AssessmentAttempt>(db, "AssessmentTitleSnapshot", "ExamTitleSnapshot");
        AssertColumn<AssessmentAttempt>(db, "AssessmentKindSnapshot", "ExamKindSnapshot");
        AssertColumn<AssessmentAttempt>(db, "ModuleTitleSnapshot", "UnitTitleSnapshot");
        AssertTable<AssessmentAnswer>(db, "ExamAnswers");
        AssertColumn<AssessmentAnswer>(db, "AssessmentAttemptId", "ExamAttemptId");
        AssertColumn<AssessmentAnswer>(db, "AssessmentQuestionId", "ExamQuestionId");
        Assert.True(db.Model.FindEntityType(typeof(AssessmentAnswer))!.FindProperty(nameof(AssessmentAnswer.AssessmentQuestionId))!.IsNullable);
        AssertTable<RetakeGrant>(db, "RetakeGrants");
        AssertColumn<RetakeGrant>(db, "CourseAssessmentId", "CourseExamId");
        AssertTable<Module>(db, "Units");
        AssertTable<Lesson>(db, "Lessons");
        AssertColumn<Lesson>(db, "ModuleId", "UnitId");
        AssertTable<CourseCheckpointDefinition>(db, "CourseUnitExamDefinitions");
        AssertColumn<CourseCheckpointDefinition>(db, "ModuleId", "UnitId");
        AssertTable<CourseCheckpointOption>(db, "CourseUnitExamOptions");
        AssertColumn<CourseCheckpointOption>(db, "CourseCheckpointDefinitionId", "CourseUnitExamDefinitionId");
        AssertTable<ModuleCheckpointProgress>(db, "UnitExamProgresses");
        AssertColumn<ModuleCheckpointProgress>(db, "CheckpointKey", "UnitExamKey");

        Assert.DoesNotContain(db.Model.GetEntityTypes(), entity => entity.GetTableName() == "CourseAssessments");
        Assert.DoesNotContain(db.Model.GetEntityTypes(), entity => entity.GetTableName() == "AssessmentAttempts");
    }

    private static void AssertTable<TEntity>(ApplicationDbContext db, string expectedTable)
    {
        Assert.Equal(expectedTable, db.Model.FindEntityType(typeof(TEntity))!.GetTableName());
    }

    private static void AssertColumn<TEntity>(ApplicationDbContext db, string propertyName, string expectedColumn)
    {
        var entity = db.Model.FindEntityType(typeof(TEntity))!;
        var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        Assert.Equal(expectedColumn, entity.FindProperty(propertyName)!.GetColumnName(table));
    }
}
