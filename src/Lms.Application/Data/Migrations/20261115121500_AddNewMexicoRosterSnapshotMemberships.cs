using Lms.Application.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lms.Application.Data.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261115121500_AddNewMexicoRosterSnapshotMemberships")]
public sealed class AddNewMexicoRosterSnapshotMemberships : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "NewMexicoRosterSnapshots",
            columns: table => new
            {
                SnapshotId = table.Column<Guid>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_NewMexicoRosterSnapshots", x => x.SnapshotId);
                table.ForeignKey(
                    name: "FK_NewMexicoRosterSnapshots_RegulatoryDataSnapshots_SnapshotId",
                    column: x => x.SnapshotId,
                    principalTable: "RegulatoryDataSnapshots",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "NewMexicoRosterFirms",
            columns: table => new
            {
                SnapshotId = table.Column<Guid>(type: "TEXT", nullable: false),
                FirmId = table.Column<Guid>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_NewMexicoRosterFirms", x => new { x.SnapshotId, x.FirmId });
                table.ForeignKey(
                    name: "FK_NewMexicoRosterFirms_NewMexicoRosterSnapshots_SnapshotId",
                    column: x => x.SnapshotId,
                    principalTable: "NewMexicoRosterSnapshots",
                    principalColumn: "SnapshotId",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_NewMexicoRosterFirms_RegulatoryFirms_FirmId",
                    column: x => x.FirmId,
                    principalTable: "RegulatoryFirms",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "NewMexicoRosterLicensees",
            columns: table => new
            {
                SnapshotId = table.Column<Guid>(type: "TEXT", nullable: false),
                LicenseeId = table.Column<Guid>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_NewMexicoRosterLicensees", x => new { x.SnapshotId, x.LicenseeId });
                table.ForeignKey(
                    name: "FK_NewMexicoRosterLicensees_NewMexicoRosterSnapshots_SnapshotId",
                    column: x => x.SnapshotId,
                    principalTable: "NewMexicoRosterSnapshots",
                    principalColumn: "SnapshotId",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_NewMexicoRosterLicensees_RegulatoryLicensees_LicenseeId",
                    column: x => x.LicenseeId,
                    principalTable: "RegulatoryLicensees",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "NewMexicoRosterSources",
            columns: table => new
            {
                SnapshotId = table.Column<Guid>(type: "TEXT", nullable: false),
                SourceRecordId = table.Column<Guid>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_NewMexicoRosterSources", x => new { x.SnapshotId, x.SourceRecordId });
                table.ForeignKey(
                    name: "FK_NewMexicoRosterSources_NewMexicoRosterSnapshots_SnapshotId",
                    column: x => x.SnapshotId,
                    principalTable: "NewMexicoRosterSnapshots",
                    principalColumn: "SnapshotId",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_NewMexicoRosterSources_RegulatorySourceRecords_SourceRecordId",
                    column: x => x.SourceRecordId,
                    principalTable: "RegulatorySourceRecords",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_NewMexicoRosterFirms_FirmId",
            table: "NewMexicoRosterFirms",
            column: "FirmId");
        migrationBuilder.CreateIndex(
            name: "IX_NewMexicoRosterLicensees_LicenseeId",
            table: "NewMexicoRosterLicensees",
            column: "LicenseeId");
        migrationBuilder.CreateIndex(
            name: "IX_NewMexicoRosterSources_SourceRecordId",
            table: "NewMexicoRosterSources",
            column: "SourceRecordId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        throw new NotSupportedException("New Mexico incremental snapshots cannot be downgraded without losing their memberships.");
    }
}
