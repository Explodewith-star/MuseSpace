using Microsoft.EntityFrameworkCore.Migrations;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Migrations;

public partial class EnforceProjectDeletionIntegrity : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(ProjectDeletionSchema.UpSql);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(ProjectDeletionSchema.DownSql);
    }
}
