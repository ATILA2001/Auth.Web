using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Auth.Web.Data.Migrations
{
    [DbContext(typeof(AuthDbContext))]
    [Migration("20260731120000_AddUserApplications")]
    public partial class AddUserApplications : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "UserApplications",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "nvarchar(450)", nullable: false),
                    ClientId = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserApplications", x => new { x.UserId, x.ClientId });
                    table.ForeignKey(
                        name: "FK_UserApplications_ApplicationClients_ClientId",
                        column: x => x.ClientId,
                        principalTable: "ApplicationClients",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_UserApplications_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_UserApplications_ClientId",
                table: "UserApplications",
                column: "ClientId");

            migrationBuilder.Sql(@"
INSERT INTO [UserApplications] ([UserId], [ClientId])
SELECT DISTINCT ua.[UserId], ar.[ClientId]
FROM [UserAreas] ua
INNER JOIN [AspNetUsers] u ON u.[Id] = ua.[UserId]
INNER JOIN [AreaRoutes] ar ON ar.[AreaId] = ua.[AreaId]
WHERE ar.[ClientId] IS NOT NULL;");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "UserApplications");
        }
    }
}
