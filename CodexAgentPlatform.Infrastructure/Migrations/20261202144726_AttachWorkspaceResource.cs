using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CodexAgentPlatform.Infrastructure.Migrations;

[DbContext(typeof(PlatformDb))]
[Migration("20261202144726_AttachWorkspaceResource")]
public sealed class AttachWorkspaceResource : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "WorkspaceResourceId", table: "Runs", type: "TEXT", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE Runs DROP COLUMN WorkspaceResourceId");
}
