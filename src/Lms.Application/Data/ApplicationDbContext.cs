using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Data;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : DbContext(options)
{
    public DbSet<Course> Courses => Set<Course>();
    public DbSet<SchoolProfile> SchoolProfiles => Set<SchoolProfile>();
    public DbSet<SchoolStaffMember> SchoolStaffMembers => Set<SchoolStaffMember>();
    public DbSet<StateLicensingEntry> StateLicensingEntries => Set<StateLicensingEntry>();
    public DbSet<Module> Modules => Set<Module>();
    public DbSet<Lesson> Lessons => Set<Lesson>();
    public DbSet<UserAccount> UserAccounts => Set<UserAccount>();
    public DbSet<EmailChallenge> EmailChallenges => Set<EmailChallenge>();
    public DbSet<ExternalIdentity> ExternalIdentities => Set<ExternalIdentity>();
    public DbSet<MailboxState> MailboxStates => Set<MailboxState>();
    public DbSet<RosterAccountRequest> RosterAccountRequests => Set<RosterAccountRequest>();
    public DbSet<Enrollment> Enrollments => Set<Enrollment>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<LessonProgress> LessonProgresses => Set<LessonProgress>();
    public DbSet<CompletionCertificate> CompletionCertificates => Set<CompletionCertificate>();
    public DbSet<CourseAssessment> CourseAssessments => Set<CourseAssessment>();
    public DbSet<AssessmentQuestion> AssessmentQuestions => Set<AssessmentQuestion>();
    public DbSet<AssessmentAttempt> AssessmentAttempts => Set<AssessmentAttempt>();
    public DbSet<AssessmentAnswer> AssessmentAnswers => Set<AssessmentAnswer>();
    public DbSet<RetakeGrant> RetakeGrants => Set<RetakeGrant>();
    public DbSet<CourseCheckpointDefinition> CourseCheckpointDefinitions => Set<CourseCheckpointDefinition>();
    public DbSet<CourseCheckpointOption> CourseCheckpointOptions => Set<CourseCheckpointOption>();
    public DbSet<ModuleCheckpointProgress> ModuleCheckpointProgresses => Set<ModuleCheckpointProgress>();
    public DbSet<ExamProctoringSession> ExamProctoringSessions => Set<ExamProctoringSession>();
    public DbSet<CourseActivitySession> CourseActivitySessions => Set<CourseActivitySession>();
    public DbSet<BrokerLearnerAssignment> BrokerLearnerAssignments => Set<BrokerLearnerAssignment>();
    public DbSet<SystemNotification> SystemNotifications => Set<SystemNotification>();
    public DbSet<LicenseComplianceReminder> LicenseComplianceReminders => Set<LicenseComplianceReminder>();
    public DbSet<RegulatoryDataSnapshot> RegulatoryDataSnapshots => Set<RegulatoryDataSnapshot>();
    public DbSet<RegulatorySourceRecord> RegulatorySourceRecords => Set<RegulatorySourceRecord>();
    public DbSet<RegulatoryFirm> RegulatoryFirms => Set<RegulatoryFirm>();
    public DbSet<RegulatoryFirmLocation> RegulatoryFirmLocations => Set<RegulatoryFirmLocation>();
    public DbSet<RegulatoryLicensee> RegulatoryLicensees => Set<RegulatoryLicensee>();
    public DbSet<RegulatoryFirmLicenseeAffiliation> RegulatoryFirmLicenseeAffiliations => Set<RegulatoryFirmLicenseeAffiliation>();
    public DbSet<NewMexicoRosterSnapshot> NewMexicoRosterSnapshots => Set<NewMexicoRosterSnapshot>();
    public DbSet<NewMexicoRosterLicensee> NewMexicoRosterLicensees => Set<NewMexicoRosterLicensee>();
    public DbSet<NewMexicoRosterFirm> NewMexicoRosterFirms => Set<NewMexicoRosterFirm>();
    public DbSet<NewMexicoRosterSource> NewMexicoRosterSources => Set<NewMexicoRosterSource>();
    public DbSet<UserRegulatoryLicenseLink> UserRegulatoryLicenseLinks => Set<UserRegulatoryLicenseLink>();
    public DbSet<CourseEligibilityPolicy> CourseEligibilityPolicies => Set<CourseEligibilityPolicy>();
    public DbSet<CourseReminder> CourseReminders => Set<CourseReminder>();
    public DbSet<ShoppingCart> ShoppingCarts => Set<ShoppingCart>();
    public DbSet<PaymentTransaction> PaymentTransactions => Set<PaymentTransaction>();
    public DbSet<PurchaseLine> PurchaseLines => Set<PurchaseLine>();
    public DbSet<PolicyDisclosureAcknowledgment> PolicyDisclosureAcknowledgments => Set<PolicyDisclosureAcknowledgment>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<Refund> Refunds => Set<Refund>();
    public DbSet<InstructorPayout> InstructorPayouts => Set<InstructorPayout>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<CourseSession> CourseSessions => Set<CourseSession>();
    public DbSet<ComplianceReminderLog> ComplianceReminderLogs => Set<ComplianceReminderLog>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Course>(entity =>
        {
            entity.HasKey(course => course.Id);
            entity.HasIndex(course => course.Slug).IsUnique();
            entity.HasIndex(course => course.OwnerInstructorId);
            entity.Property(course => course.Title).HasMaxLength(120).IsRequired();
            entity.Property(course => course.Level).HasMaxLength(40).IsRequired();
            entity.Property(course => course.State).HasMaxLength(100);
            entity.Property(course => course.Tier).HasMaxLength(40);
            entity.Property(course => course.Price).HasPrecision(18, 2);
            entity.Property(course => course.ReviewStatus).HasMaxLength(30).IsRequired().HasDefaultValue(CourseReviewStatuses.Draft);
            entity.Property(course => course.ReviewNote).HasMaxLength(1000);
        });

        modelBuilder.Entity<Module>(entity =>
        {
            entity.ToTable("Units");
            entity.HasKey(module => module.Id);
            entity.Property(module => module.Title).HasMaxLength(160).IsRequired();
            entity.HasIndex(module => module.CourseId).HasDatabaseName("IX_Units_CourseId");
            entity.HasOne(module => module.Course)
                .WithMany(course => course.Modules)
                .HasForeignKey(module => module.CourseId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Lesson>(entity =>
        {
            entity.ToTable("Lessons");
            entity.HasKey(lesson => lesson.Id);
            entity.Property(lesson => lesson.Title).HasMaxLength(160).IsRequired();
            entity.Property(lesson => lesson.ContentType).HasMaxLength(40).IsRequired();
            entity.Property(lesson => lesson.ModuleId).HasColumnName("UnitId");
            entity.HasIndex(lesson => lesson.ModuleId).HasDatabaseName("IX_Lessons_UnitId");
            entity.HasOne(lesson => lesson.Module)
                .WithMany(module => module.Lessons)
                .HasForeignKey(lesson => lesson.ModuleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserAccount>(entity =>
        {
            entity.HasKey(user => user.Id);
            entity.Property(user => user.Email).HasMaxLength(160).IsRequired();
            entity.Property(user => user.DisplayName).HasMaxLength(120).IsRequired();
            entity.Property(user => user.LegalName).HasMaxLength(160);
            entity.Property(user => user.LicenseNumber).HasMaxLength(40);
            entity.Property(user => user.PhoneNumber).HasMaxLength(40);
            entity.Property(user => user.PermanentAddress).HasMaxLength(500);
            entity.Property(user => user.LicenseType).HasMaxLength(10);
            entity.Property(user => user.LicenseRenewalDueDateSource).HasMaxLength(20).IsRequired().HasDefaultValue(LicenseDateProvenance.Unknown);
            entity.Property(user => user.Role).HasMaxLength(40).IsRequired();
            entity.HasIndex(user => user.Email).IsUnique();
            entity.HasIndex(user => user.PasswordExpiresAt);
            entity.HasIndex(user => user.LockoutEndUtc);
            entity.HasIndex(user => user.InitialLicensureDate);
            entity.HasIndex(user => user.BicEligibleAt);
            entity.HasIndex(user => user.ContinuingEducationDueDate);
            entity.HasIndex(user => user.LicenseRenewalDueDate);
        });

        modelBuilder.Entity<SchoolStaffMember>()
            .HasOne<UserAccount>().WithMany().HasForeignKey(member => member.UserAccountId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<StateLicensingEntry>(entity =>
        {
            entity.HasKey(entry => entry.Id);
            entity.HasIndex(entry => entry.SeedKey).IsUnique();
            entity.HasIndex(entry => entry.State);
            entity.Property(entry => entry.State).HasMaxLength(100).IsRequired();
            entity.Property(entry => entry.Question).HasMaxLength(500).IsRequired();
            entity.Property(entry => entry.Answer).IsRequired();
            entity.Property(entry => entry.SourceNotes).IsRequired();
        });

        modelBuilder.Entity<MailboxState>(entity =>
        {
            entity.HasIndex(item => new { item.UserAccountId, item.AccountKey, item.MessageId }).IsUnique();
            entity.HasOne<UserAccount>().WithMany().HasForeignKey(item => item.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ExternalIdentity>(entity =>
        {
            entity.Property(item => item.Issuer).HasMaxLength(200).IsRequired();
            entity.Property(item => item.Subject).HasMaxLength(255).IsRequired();
            entity.HasIndex(item => new { item.Issuer, item.Subject }).IsUnique();
            entity.HasOne(item => item.UserAccount).WithMany().HasForeignKey(item => item.UserAccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RosterAccountRequest>(entity =>
        {
            entity.HasIndex(item => new { item.UserAccountId, item.RegulatoryLicenseeId }).IsUnique();
            entity.HasIndex(item => new { item.Status, item.SubmittedAtUtc });
            entity.Property(item => item.Status).HasMaxLength(20).IsRequired();
            entity.Property(item => item.ReviewNote).HasMaxLength(1000).IsRequired();
            entity.HasOne(item => item.UserAccount).WithMany().HasForeignKey(item => item.UserAccountId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.RegulatoryLicensee).WithMany().HasForeignKey(item => item.RegulatoryLicenseeId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<EmailChallenge>(entity =>
        {
            entity.HasIndex(item => new { item.UserAccountId, item.Purpose });
            entity.Property(item => item.Purpose).HasMaxLength(30).IsRequired();
            entity.Property(item => item.SecretHash).HasMaxLength(64).IsRequired();
            entity.HasOne(item => item.UserAccount).WithMany().HasForeignKey(item => item.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<LicenseComplianceReminder>(entity =>
        {
            entity.HasKey(reminder => reminder.Id);
            entity.Property(reminder => reminder.ReminderType).HasMaxLength(80).IsRequired();
            entity.HasIndex(reminder => new { reminder.UserAccountId, reminder.ReminderType, reminder.DueAtUtc }).IsUnique();
            entity.HasOne(reminder => reminder.UserAccount)
                .WithMany()
                .HasForeignKey(reminder => reminder.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RegulatoryDataSnapshot>(entity =>
        {
            entity.HasKey(snapshot => snapshot.Id);
            entity.Property(snapshot => snapshot.State).HasMaxLength(40).IsRequired();
            entity.Property(snapshot => snapshot.SourceName).HasMaxLength(120).IsRequired();
            entity.Property(snapshot => snapshot.SourceUrl).HasMaxLength(1000).IsRequired();
            entity.Property(snapshot => snapshot.ParserVersion).HasMaxLength(80);
            entity.Property(snapshot => snapshot.AcquisitionCost).HasPrecision(18, 2);
            entity.Property(snapshot => snapshot.Status).HasMaxLength(30).IsRequired();
            entity.HasIndex(snapshot => new { snapshot.State, snapshot.Status, snapshot.RetrievedAtUtc });
        });

        modelBuilder.Entity<RegulatorySourceRecord>(entity =>
        {
            entity.HasKey(record => record.Id);
            entity.Property(record => record.LicensePrefix).HasMaxLength(20);
            entity.Property(record => record.LicenseNumber).HasMaxLength(40);
            entity.Property(record => record.LicenseType).HasMaxLength(120);
            entity.Property(record => record.LicenseStatus).HasMaxLength(40);
            entity.Property(record => record.SourceRecordJson).IsRequired();
            entity.HasIndex(record => new { record.SnapshotId, record.SourceRowNumber }).IsUnique();
            entity.HasIndex(record => new { record.SnapshotId, record.LicenseType, record.LicenseStatus });
            entity.HasOne(record => record.Snapshot)
                .WithMany(snapshot => snapshot.SourceRecords)
                .HasForeignKey(record => record.SnapshotId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RegulatoryFirm>(entity =>
        {
            entity.HasKey(firm => firm.Id);
            entity.Property(firm => firm.State).HasMaxLength(40).IsRequired();
            entity.Property(firm => firm.LicenseNumber).HasMaxLength(40).IsRequired();
            entity.Property(firm => firm.LegalName).HasMaxLength(200).IsRequired();
            entity.Property(firm => firm.TradeName).HasMaxLength(1000);
            entity.Property(firm => firm.LicenseStatus).HasMaxLength(40);
            entity.Property(firm => firm.Address).HasMaxLength(500);
            entity.Property(firm => firm.QualifyingBrokerName).HasMaxLength(160);
            entity.HasIndex(firm => new { firm.SnapshotId, firm.State, firm.LicenseNumber }).IsUnique();
            entity.HasOne(firm => firm.Snapshot)
                .WithMany(snapshot => snapshot.Firms)
                .HasForeignKey(firm => firm.SnapshotId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RegulatoryFirmLocation>(entity =>
        {
            entity.HasKey(location => location.Id);
            entity.Property(location => location.State).HasMaxLength(40).IsRequired();
            entity.Property(location => location.RegistrationNumber).HasMaxLength(40).IsRequired();
            entity.Property(location => location.Name).HasMaxLength(200).IsRequired();
            entity.Property(location => location.Address).HasMaxLength(500);
            entity.Property(location => location.Kind).HasMaxLength(60).IsRequired();
            entity.Property(location => location.MatchMethod).HasMaxLength(40);
            entity.HasIndex(location => new { location.SnapshotId, location.State, location.RegistrationNumber }).IsUnique();
            entity.HasIndex(location => location.FirmId);
            entity.HasOne(location => location.Snapshot)
                .WithMany()
                .HasForeignKey(location => location.SnapshotId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(location => location.Firm)
                .WithMany(firm => firm.Locations)
                .HasForeignKey(location => location.FirmId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RegulatoryLicensee>(entity =>
        {
            entity.HasKey(licensee => licensee.Id);
            entity.Property(licensee => licensee.State).HasMaxLength(40).IsRequired();
            entity.Property(licensee => licensee.LicenseNumber).HasMaxLength(40).IsRequired();
            entity.Property(licensee => licensee.Name).HasMaxLength(160).IsRequired();
            entity.Property(licensee => licensee.LicenseType).HasMaxLength(40);
            entity.Property(licensee => licensee.LicenseLevel).HasMaxLength(20);
            entity.Property(licensee => licensee.LicenseStatus).HasMaxLength(40);
            entity.HasIndex(licensee => new
            {
                licensee.SnapshotId,
                licensee.State,
                licensee.LicenseNumber,
                licensee.LicenseType,
                licensee.LicenseStatus,
                licensee.LicenseRenewalDate
            });
            entity.HasIndex(licensee => new { licensee.State, licensee.LicenseNumber });
            entity.HasOne(licensee => licensee.Snapshot)
                .WithMany(snapshot => snapshot.Licensees)
                .HasForeignKey(licensee => licensee.SnapshotId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RegulatoryFirmLicenseeAffiliation>(entity =>
        {
            entity.HasKey(affiliation => affiliation.Id);
            entity.Property(affiliation => affiliation.BrokerInChargeName).HasMaxLength(160);
            entity.Property(affiliation => affiliation.ContactEmail).HasMaxLength(254);
            entity.HasIndex(affiliation => new { affiliation.SnapshotId, affiliation.FirmId, affiliation.LicenseeId }).IsUnique();
            entity.HasOne(affiliation => affiliation.Snapshot)
                .WithMany()
                .HasForeignKey(affiliation => affiliation.SnapshotId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(affiliation => affiliation.Firm)
                .WithMany(firm => firm.LicenseeAffiliations)
                .HasForeignKey(affiliation => affiliation.FirmId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(affiliation => affiliation.Licensee)
                .WithMany(licensee => licensee.FirmAffiliations)
                .HasForeignKey(affiliation => affiliation.LicenseeId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NewMexicoRosterSnapshot>(entity =>
        {
            entity.HasKey(item => item.SnapshotId);
            entity.HasOne<RegulatoryDataSnapshot>()
                .WithMany()
                .HasForeignKey(item => item.SnapshotId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NewMexicoRosterLicensee>(entity =>
        {
            entity.HasKey(item => new { item.SnapshotId, item.LicenseeId });
            entity.HasIndex(item => item.LicenseeId);
            entity.HasOne<NewMexicoRosterSnapshot>()
                .WithMany()
                .HasForeignKey(item => item.SnapshotId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<RegulatoryLicensee>()
                .WithMany()
                .HasForeignKey(item => item.LicenseeId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<NewMexicoRosterFirm>(entity =>
        {
            entity.HasKey(item => new { item.SnapshotId, item.FirmId });
            entity.HasIndex(item => item.FirmId);
            entity.HasOne<NewMexicoRosterSnapshot>()
                .WithMany()
                .HasForeignKey(item => item.SnapshotId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<RegulatoryFirm>()
                .WithMany()
                .HasForeignKey(item => item.FirmId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<NewMexicoRosterSource>(entity =>
        {
            entity.HasKey(item => new { item.SnapshotId, item.SourceRecordId });
            entity.HasIndex(item => item.SourceRecordId);
            entity.HasOne<NewMexicoRosterSnapshot>()
                .WithMany()
                .HasForeignKey(item => item.SnapshotId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<RegulatorySourceRecord>()
                .WithMany()
                .HasForeignKey(item => item.SourceRecordId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<UserRegulatoryLicenseLink>(entity =>
        {
            entity.HasKey(link => link.Id);
            entity.HasIndex(link => link.UserAccountId).IsUnique();
            entity.HasIndex(link => new { link.RegulatorySnapshotId, link.RegulatoryLicenseeId });
            entity.HasOne(link => link.UserAccount)
                .WithMany(user => user.RegulatoryLicenseLinks)
                .HasForeignKey(link => link.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(link => link.RegulatorySnapshot)
                .WithMany()
                .HasForeignKey(link => link.RegulatorySnapshotId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(link => link.RegulatoryLicensee)
                .WithMany()
                .HasForeignKey(link => link.RegulatoryLicenseeId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CourseEligibilityPolicy>(entity =>
        {
            entity.HasKey(policy => policy.Id);
            entity.Property(policy => policy.State).HasMaxLength(40).IsRequired();
            entity.Property(policy => policy.LicenseLevel).HasMaxLength(20);
            entity.Property(policy => policy.ComplianceType).HasMaxLength(40).IsRequired();
            entity.Property(policy => policy.ContinuingEducationType).HasMaxLength(40);
            entity.Property(policy => policy.EligibilityMessage).HasMaxLength(500).IsRequired();
            entity.HasIndex(policy => new { policy.State, policy.LicenseLevel, policy.ComplianceType, policy.EffectiveFrom });
        });

        modelBuilder.Entity<Enrollment>(entity =>
        {
            entity.HasKey(enrollment => enrollment.Id);
            entity.Property(enrollment => enrollment.EnrollmentSource).HasMaxLength(40).IsRequired();
            entity.Property(enrollment => enrollment.ConsentStatus).HasMaxLength(40).IsRequired();
            entity.Property(enrollment => enrollment.ProgressPercent).HasPrecision(5, 2);
            entity.HasIndex(enrollment => new { enrollment.UserAccountId, enrollment.CourseId }).IsUnique();
            entity.HasIndex(enrollment => new { enrollment.SponsoredByBrokerUserId, enrollment.EnrollmentSource });
            entity.HasIndex(enrollment => new { enrollment.DueAtUtc, enrollment.Completed });
            entity.HasIndex(enrollment => new { enrollment.UserAccountId, enrollment.DueAtUtc });

            entity.HasOne(enrollment => enrollment.UserAccount)
                .WithMany(user => user.Enrollments)
                .HasForeignKey(enrollment => enrollment.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(enrollment => enrollment.Course)
                .WithMany(course => course.Enrollments)
                .HasForeignKey(enrollment => enrollment.CourseId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne<UserAccount>()
                .WithMany()
                .HasForeignKey(enrollment => enrollment.SponsoredByBrokerUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<AuditLog>(entity =>
        {
            entity.HasKey(audit => audit.Id);
            entity.Property(audit => audit.ActorEmail).HasMaxLength(160).IsRequired();
            entity.Property(audit => audit.Action).HasMaxLength(80).IsRequired();
            entity.Property(audit => audit.TargetType).HasMaxLength(80).IsRequired();
            entity.Property(audit => audit.Details).HasMaxLength(800);
            entity.HasIndex(audit => audit.CreatedAt);
            entity.HasIndex(audit => audit.Action);
        });

        modelBuilder.Entity<LessonProgress>(entity =>
        {
            entity.HasKey(progress => progress.Id);
            entity.HasIndex(progress => new { progress.UserAccountId, progress.LessonId }).IsUnique();

            entity.HasOne(progress => progress.UserAccount)
                .WithMany(user => user.LessonProgresses)
                .HasForeignKey(progress => progress.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(progress => progress.Lesson)
                .WithMany(lesson => lesson.LessonProgresses)
                .HasForeignKey(progress => progress.LessonId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CompletionCertificate>(entity =>
        {
            entity.HasKey(certificate => certificate.Id);
            entity.Property(certificate => certificate.CertificateNumber).HasMaxLength(60).IsRequired();
            entity.Property(certificate => certificate.VerificationCode).HasMaxLength(64).IsRequired();
            entity.Property(certificate => certificate.RevocationReason).HasMaxLength(300);
            entity.HasIndex(certificate => certificate.CertificateNumber).IsUnique();
            entity.HasIndex(certificate => certificate.VerificationCode).IsUnique();
            entity.HasIndex(certificate => new { certificate.UserAccountId, certificate.ExpiresAt });

            entity.HasOne(certificate => certificate.UserAccount)
                .WithMany(user => user.CompletionCertificates)
                .HasForeignKey(certificate => certificate.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(certificate => certificate.Course)
                .WithMany(course => course.CompletionCertificates)
                .HasForeignKey(certificate => certificate.CourseId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(certificate => certificate.Enrollment)
                .WithOne(enrollment => enrollment.CompletionCertificate)
                .HasForeignKey<CompletionCertificate>(certificate => certificate.EnrollmentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CourseAssessment>(entity =>
        {
            entity.ToTable("CourseExams");
            entity.HasKey(assessment => assessment.Id);
            entity.Property(assessment => assessment.ModuleId).HasColumnName("UnitId");
            entity.Property(assessment => assessment.Kind)
                .HasMaxLength(20)
                .IsRequired()
                .HasDefaultValue(CourseAssessmentKinds.Standard);
            entity.Property(assessment => assessment.ContentVersion).HasDefaultValue(1);
            entity.Property(assessment => assessment.OrderIndex).HasDefaultValue(0);
            entity.Property(assessment => assessment.Title).HasMaxLength(160).IsRequired();
            entity.Property(assessment => assessment.PassPercent).HasPrecision(5, 2);
            entity.HasIndex(assessment => new { assessment.CourseId, assessment.IsRequired })
                .HasDatabaseName("IX_CourseExams_CourseId_IsRequired");
            entity.HasIndex(assessment => assessment.ModuleId)
                .HasDatabaseName("IX_CourseExams_UnitId");

            entity.HasOne(assessment => assessment.Course)
                .WithMany(course => course.Assessments)
                .HasForeignKey(assessment => assessment.CourseId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Ignore(assessment => assessment.Module);
        });

        modelBuilder.Entity<AssessmentQuestion>(entity =>
        {
            entity.ToTable("ExamQuestions");
            entity.HasKey(question => question.Id);
            entity.Property(question => question.CourseAssessmentId).HasColumnName("CourseExamId");
            entity.Property(question => question.Prompt).HasMaxLength(500).IsRequired();
            entity.Property(question => question.OptionA).HasMaxLength(220).IsRequired();
            entity.Property(question => question.OptionB).HasMaxLength(220).IsRequired();
            entity.Property(question => question.OptionC).HasMaxLength(220).IsRequired();
            entity.Property(question => question.OptionD).HasMaxLength(220).IsRequired();
            entity.Property(question => question.CorrectOption).HasMaxLength(1).IsRequired();
            entity.Property(question => question.FeedbackText).HasMaxLength(500);
            entity.HasIndex(question => new { question.CourseAssessmentId, question.OrderIndex })
                .HasDatabaseName("IX_ExamQuestions_CourseExamId_OrderIndex");

            entity.HasOne(question => question.CourseAssessment)
                .WithMany(assessment => assessment.Questions)
                .HasForeignKey(question => question.CourseAssessmentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AssessmentAttempt>(entity =>
        {
            entity.ToTable("ExamAttempts");
            entity.HasKey(attempt => attempt.Id);
            entity.Property(attempt => attempt.CourseAssessmentId).HasColumnName("CourseExamId");
            entity.Property(attempt => attempt.ScorePercent).HasPrecision(5, 2);
            entity.Property(attempt => attempt.FeedbackSummary).HasMaxLength(500);
            entity.Property(attempt => attempt.AssessmentTitleSnapshot).HasColumnName("ExamTitleSnapshot").HasMaxLength(160);
            entity.Property(attempt => attempt.AssessmentKindSnapshot).HasColumnName("ExamKindSnapshot").HasMaxLength(20);
            entity.Property(attempt => attempt.ModuleTitleSnapshot).HasColumnName("UnitTitleSnapshot").HasMaxLength(160);
            entity.Property(attempt => attempt.ExamVersion).HasDefaultValue(1);
            entity.HasIndex(attempt => new { attempt.CourseAssessmentId, attempt.UserAccountId, attempt.SubmittedAt })
                .HasDatabaseName("IX_ExamAttempts_CourseExamId_UserAccountId_SubmittedAt");
            entity.HasIndex(attempt => attempt.ExamProctoringSessionId)
                .IsUnique()
                .HasDatabaseName("IX_ExamAttempts_ExamProctoringSessionId");
            entity.HasIndex(attempt => attempt.UserAccountId)
                .HasDatabaseName("IX_ExamAttempts_UserAccountId");

            entity.HasOne(attempt => attempt.CourseAssessment)
                .WithMany(assessment => assessment.Attempts)
                .HasForeignKey(attempt => attempt.CourseAssessmentId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(attempt => attempt.UserAccount)
                .WithMany(user => user.AssessmentAttempts)
                .HasForeignKey(attempt => attempt.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AssessmentAnswer>(entity =>
        {
            entity.ToTable("ExamAnswers");
            entity.HasKey(answer => answer.Id);
            entity.Property(answer => answer.AssessmentAttemptId).HasColumnName("ExamAttemptId");
            entity.Property(answer => answer.AssessmentQuestionId).HasColumnName("ExamQuestionId");
            entity.Property(answer => answer.QuestionOrderSnapshot).HasDefaultValue(0);
            entity.Property(answer => answer.SelectedOption).HasMaxLength(1).IsRequired();
            entity.HasIndex(answer => new { answer.AssessmentAttemptId, answer.AssessmentQuestionId })
                .IsUnique()
                .HasDatabaseName("IX_ExamAnswers_ExamAttemptId_ExamQuestionId");
            entity.HasIndex(answer => answer.AssessmentQuestionId)
                .HasDatabaseName("IX_ExamAnswers_ExamQuestionId");

            entity.HasOne(answer => answer.AssessmentAttempt)
                .WithMany(attempt => attempt.Answers)
                .HasForeignKey(answer => answer.AssessmentAttemptId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(answer => answer.AssessmentQuestion)
                .WithMany(question => question.Answers)
                .HasForeignKey(answer => answer.AssessmentQuestionId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<RetakeGrant>(entity =>
        {
            entity.ToTable("RetakeGrants");
            entity.HasKey(grant => grant.Id);
            entity.Property(grant => grant.CourseAssessmentId).HasColumnName("CourseExamId");
            entity.HasIndex(grant => new { grant.CourseAssessmentId, grant.UserAccountId })
                .IsUnique()
                .HasDatabaseName("IX_RetakeGrants_CourseExamId_UserAccountId");

            entity.HasOne(grant => grant.CourseAssessment)
                .WithMany()
                .HasForeignKey(grant => grant.CourseAssessmentId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(grant => grant.UserAccount)
                .WithMany()
                .HasForeignKey(grant => grant.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(grant => grant.GrantedByAdmin)
                .WithMany()
                .HasForeignKey(grant => grant.GrantedByAdminId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CourseCheckpointDefinition>(entity =>
        {
            entity.ToTable("CourseUnitExamDefinitions");
            entity.HasKey(definition => definition.Id);
            entity.Property(definition => definition.ModuleId).HasColumnName("UnitId");
            entity.Property(definition => definition.Key).HasMaxLength(80).IsRequired();
            entity.Property(definition => definition.Title).HasMaxLength(160).IsRequired();
            entity.Property(definition => definition.Prompt).HasMaxLength(500).IsRequired();
            entity.Property(definition => definition.Description).HasMaxLength(500);
            entity.HasIndex(definition => new { definition.CourseId, definition.Key })
                .IsUnique()
                .HasDatabaseName("IX_CourseUnitExamDefinitions_CourseId_Key");
            entity.HasIndex(definition => definition.ModuleId)
                .HasDatabaseName("IX_CourseUnitExamDefinitions_UnitId");

            entity.HasOne(definition => definition.Course)
                .WithMany()
                .HasForeignKey(definition => definition.CourseId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(definition => definition.Module)
                .WithMany()
                .HasForeignKey(definition => definition.ModuleId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<CourseCheckpointOption>(entity =>
        {
            entity.ToTable("CourseUnitExamOptions");
            entity.HasKey(option => option.Id);
            entity.Property(option => option.CourseCheckpointDefinitionId).HasColumnName("CourseUnitExamDefinitionId");
            entity.Property(option => option.Key).HasMaxLength(80).IsRequired();
            entity.Property(option => option.Label).HasMaxLength(220).IsRequired();
            entity.HasIndex(option => new { option.CourseCheckpointDefinitionId, option.OrderIndex })
                .HasDatabaseName("IX_CourseUnitExamOptions_CourseUnitExamDefinitionId_OrderIndex");

            entity.HasOne(option => option.CourseCheckpointDefinition)
                .WithMany(definition => definition.Options)
                .HasForeignKey(option => option.CourseCheckpointDefinitionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ModuleCheckpointProgress>(entity =>
        {
            entity.ToTable("UnitExamProgresses");
            entity.HasKey(progress => progress.Id);
            entity.Property(progress => progress.CheckpointKey).HasColumnName("UnitExamKey");
            entity.Property(progress => progress.CheckpointKey).HasMaxLength(80).IsRequired();
            entity.HasIndex(progress => new { progress.UserAccountId, progress.CourseId, progress.CheckpointKey })
                .IsUnique()
                .HasDatabaseName("IX_UnitExamProgresses_UserAccountId_CourseId_UnitExamKey");
            entity.HasIndex(progress => progress.CourseId)
                .HasDatabaseName("IX_UnitExamProgresses_CourseId");

            entity.HasOne(progress => progress.UserAccount)
                .WithMany(user => user.ModuleCheckpointProgresses)
                .HasForeignKey(progress => progress.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(progress => progress.Course)
                .WithMany(course => course.ModuleCheckpointProgresses)
                .HasForeignKey(progress => progress.CourseId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BrokerLearnerAssignment>(entity =>
        {
            entity.HasKey(assignment => assignment.Id);
            entity.HasIndex(assignment => new { assignment.BrokerUserId, assignment.LearnerUserId }).IsUnique();
            entity.HasIndex(assignment => assignment.LearnerUserId);

            entity.HasOne(assignment => assignment.BrokerUser)
                .WithMany(user => user.BrokerAssignments)
                .HasForeignKey(assignment => assignment.BrokerUserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(assignment => assignment.LearnerUser)
                .WithMany(user => user.LearnerAssignments)
                .HasForeignKey(assignment => assignment.LearnerUserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(assignment => assignment.AssignedByUser)
                .WithMany()
                .HasForeignKey(assignment => assignment.AssignedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<SystemNotification>(entity =>
        {
            entity.HasKey(notification => notification.Id);
            entity.Property(notification => notification.Category).HasMaxLength(80).IsRequired();
            entity.Property(notification => notification.Title).HasMaxLength(160).IsRequired();
            entity.Property(notification => notification.Message).HasMaxLength(600).IsRequired();
            entity.HasIndex(notification => new { notification.RecipientUserId, notification.ReadAt, notification.CreatedAt });

            entity.HasOne(notification => notification.RecipientUser)
                .WithMany(user => user.Notifications)
                .HasForeignKey(notification => notification.RecipientUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CourseReminder>(entity =>
        {
            entity.HasKey(reminder => reminder.Id);
            entity.Property(reminder => reminder.ReminderType).HasMaxLength(40).IsRequired();
            entity.Property(reminder => reminder.Message).HasMaxLength(500);
            entity.HasIndex(reminder => new { reminder.EnrollmentId, reminder.ReminderType }).IsUnique();
            entity.HasIndex(reminder => reminder.SentAt);

            entity.HasOne(reminder => reminder.Enrollment)
                .WithMany(enrollment => enrollment.Reminders)
                .HasForeignKey(reminder => reminder.EnrollmentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ShoppingCart>(entity =>
        {
            entity.HasKey(cart => cart.Id);
            entity.HasIndex(cart => cart.LearnerId).IsUnique();
            entity.OwnsMany(cart => cart.Items, items =>
            {
                items.WithOwner().HasForeignKey("ShoppingCartId");
                items.HasKey("Id");
            });
        });

        modelBuilder.Entity<PaymentTransaction>(entity =>
        {
            entity.HasKey(transaction => transaction.Id);
            entity.Property(transaction => transaction.Status).HasMaxLength(50).IsRequired();
            entity.Property(transaction => transaction.Amount).HasPrecision(18, 2);
            entity.Property(transaction => transaction.StripePaymentIntentId).HasMaxLength(120);
            entity.Property(transaction => transaction.FailureReason).HasMaxLength(300);
            entity.HasIndex(transaction => new { transaction.LearnerId, transaction.CreatedAt });
            entity.HasIndex(transaction => transaction.Status);

            entity.HasOne(transaction => transaction.Learner)
                .WithMany()
                .HasForeignKey(transaction => transaction.LearnerId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Invoice>(entity =>
        {
            entity.HasKey(invoice => invoice.Id);
            entity.Property(invoice => invoice.InvoiceNumber).HasMaxLength(50).IsRequired();
            entity.Property(invoice => invoice.EmailAddress).HasMaxLength(160);
            entity.HasIndex(invoice => invoice.InvoiceNumber).IsUnique();
            entity.HasIndex(invoice => new { invoice.PaymentTransactionId, invoice.IssuedAt });

            entity.HasOne(invoice => invoice.PaymentTransaction)
                .WithMany(transaction => transaction.Invoices)
                .HasForeignKey(invoice => invoice.PaymentTransactionId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}