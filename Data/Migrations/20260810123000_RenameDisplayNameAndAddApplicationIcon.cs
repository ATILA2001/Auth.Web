using Auth.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Auth.Web.Data.Migrations;

[DbContext(typeof(AuthDbContext))]
[Migration("20260810123000_RenameDisplayNameAndAddApplicationIcon")]
public partial class RenameDisplayNameAndAddApplicationIcon : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameColumn(
            name: "DisplayName",
            table: "ApplicationClients",
            newName: "Description");

        migrationBuilder.AddColumn<string>(
            name: "Icon",
            table: "ApplicationClients",
            type: "nvarchar(max)",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Icon",
            table: "ApplicationClients");

        migrationBuilder.RenameColumn(
            name: "Description",
            table: "ApplicationClients",
            newName: "DisplayName");
    }
}
