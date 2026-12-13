using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BrokerDesk.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ProductCarrierTenantFk : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Products_Carriers_CarrierId",
                table: "Products");

            migrationBuilder.DropIndex(
                name: "IX_Products_CarrierId",
                table: "Products");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_Carriers_Id_TenantId",
                table: "Carriers",
                columns: new[] { "Id", "TenantId" });

            migrationBuilder.CreateIndex(
                name: "IX_Products_CarrierId_TenantId",
                table: "Products",
                columns: new[] { "CarrierId", "TenantId" });

            migrationBuilder.CreateIndex(
                name: "IX_Carriers_Id_TenantId",
                table: "Carriers",
                columns: new[] { "Id", "TenantId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Products_Carriers_CarrierId_TenantId",
                table: "Products",
                columns: new[] { "CarrierId", "TenantId" },
                principalTable: "Carriers",
                principalColumns: new[] { "Id", "TenantId" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Products_Carriers_CarrierId_TenantId",
                table: "Products");

            migrationBuilder.DropIndex(
                name: "IX_Products_CarrierId_TenantId",
                table: "Products");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_Carriers_Id_TenantId",
                table: "Carriers");

            migrationBuilder.DropIndex(
                name: "IX_Carriers_Id_TenantId",
                table: "Carriers");

            migrationBuilder.CreateIndex(
                name: "IX_Products_CarrierId",
                table: "Products",
                column: "CarrierId");

            migrationBuilder.AddForeignKey(
                name: "FK_Products_Carriers_CarrierId",
                table: "Products",
                column: "CarrierId",
                principalTable: "Carriers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
