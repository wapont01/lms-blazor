using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lms.Application.Data.Migrations
{
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20261213152000_ExpandRegulatoryFirmTradeName")]
    public partial class ExpandRegulatoryFirmTradeName : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // SQLite TEXT columns do not enforce maxLength; the expanded limit is model metadata.
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // SQLite requires no physical rollback for this model-only metadata change.
        }
    }
}
