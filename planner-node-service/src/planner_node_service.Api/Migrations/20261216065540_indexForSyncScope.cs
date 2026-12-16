using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace planner_node_service.Api.Migrations
{
    /// <inheritdoc />
    public partial class indexForSyncScope : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_SyncScopeAccess_AccountId_Permission_ScopeId",
                table: "SyncScopeAccess",
                columns: new[] { "AccountId", "Permission", "ScopeId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SyncScopeAccess_AccountId_Permission_ScopeId",
                table: "SyncScopeAccess");
        }
    }
}
