# Exam Outcomes Milestone Release Checklist

## Scope Included

- Retake policy controls per required exam:
  - Max retakes per learner
  - Cooldown minutes between attempts
- Learner outcomes loop:
  - Attempt history
  - Failed-question review with remediation feedback text
- Admin controls:
  - Create/add retake grants
  - Edit grant attempts
  - Revoke grants
- Broker visibility:
  - Exam-blocked learners dashboard section

## Pre-Release Validation

1. Run application tests:
   - `dotnet test src/Lms.Application.Tests/Lms.Application.Tests.csproj`
2. Build web app:
   - Stop running app process first on Windows to avoid locked DLLs
   - `dotnet build src/Lms.Web/Lms.Web.csproj`
3. Manual smoke checks:
   - Login as Admin and verify in Exam Editor:
     - Grant retake
     - Update existing grant
     - Revoke grant
   - Login as Broker and verify "Exam-Blocked Learners" renders
   - Login as Learner and verify exam gate + submit UI renders on enrolled course detail page

## Data/Schema Expectations

- The EF model uses `Module`, `CourseAssessment`, and related names in code while mapping to the existing `Units`, `CourseExams`, `ExamQuestions`, `ExamAttempts`, `ExamAnswers`, and `UnitExamProgresses` schema. Do not create parallel tables or migrate the live database as part of this naming refactor.
- Required tables/columns exist:
  - `CourseExams.MaxRetakesPerLearner`
  - `CourseExams.RetakeCooldownMinutes`
  - `ExamQuestions.FeedbackText`
  - `ExamAttempts.AttemptNumber`
  - `ExamAttempts.FeedbackSummary`
  - `RetakeGrants`
- Startup schema bootstrap should be idempotent in `src/Lms.Web/Program.cs`

## Audit Log Expectations

Verify these events appear when actions are performed:

- `exam.retake.granted`
- `exam.retake.updated`
- `exam.retake.revoked`
- `exam.updated` (when admin saves exam content)

## Known Operational Notes

- On Windows, `Lms.Web` can lock `Lms.Application.dll` / `Lms.Domain.dll` during build.
- If build shows `MSB3026` copy/retry warnings, stop the running web process and rebuild.

## Rollback Plan

1. Stop app process.
2. Re-deploy previous known-good build artifacts.
3. Restore previous SQLite database backup if data rollback is required.
4. Restart app and run login + course detail smoke checks.

## Sign-Off

- [x] Engineering sign-off (2026-07-26 19:19:02 -05:00)
- [x] QA sign-off (2026-07-26 19:19:02 -05:00, application tests + UI suite including retake flows)
- [ ] Product sign-off
- [x] Release timestamp recorded (2026-07-26 19:19:02 -05:00)
