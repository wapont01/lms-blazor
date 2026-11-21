namespace Lms.Domain.Entities;

public class NewMexicoRosterSnapshot
{
    public Guid SnapshotId { get; set; }
}

public class NewMexicoRosterLicensee
{
    public Guid SnapshotId { get; set; }
    public Guid LicenseeId { get; set; }
}

public class NewMexicoRosterFirm
{
    public Guid SnapshotId { get; set; }
    public Guid FirmId { get; set; }
}

public class NewMexicoRosterSource
{
    public Guid SnapshotId { get; set; }
    public Guid SourceRecordId { get; set; }
}
