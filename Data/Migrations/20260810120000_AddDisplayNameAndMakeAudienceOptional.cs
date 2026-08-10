using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Auth.Web.Data.Migrations;

[DbContext(typeof(AuthDbContext))]
[Migration("20260810120000_AddDisplayNameAndMakeAudienceOptional")]
public partial class AddDisplayNameAndMakeAudienceOptional : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DisplayName",
            table: "ApplicationClients",
            type: "nvarchar(max)",
            nullable: true);

        migrationBuilder.Sql("""
            UPDATE [ApplicationClients]
            SET [DisplayName] = COALESCE(NULLIF(LTRIM(RTRIM([Audience])), ''), [ClientId])
            """);

        migrationBuilder.AlterColumn<string>(
            name: "Audience",
            table: "ApplicationClients",
            type: "nvarchar(max)",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "nvarchar(max)");

        migrationBuilder.AlterColumn<string>(
            name: "DisplayName",
            table: "ApplicationClients",
            type: "nvarchar(max)",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "nvarchar(max)",
            oldNullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("UPDATE [ApplicationClients] SET [Audience] = N'' WHERE [Audience] IS NULL");

        migrationBuilder.AlterColumn<string>(
            name: "Audience",
            table: "ApplicationClients",
            type: "nvarchar(max)",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "nvarchar(max)",
            oldNullable: true);

        migrationBuilder.DropColumn(
            name: "DisplayName",
            table: "ApplicationClients");
    }
}
