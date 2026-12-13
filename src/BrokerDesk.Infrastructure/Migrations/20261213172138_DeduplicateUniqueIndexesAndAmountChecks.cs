using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BrokerDesk.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DeduplicateUniqueIndexesAndAmountChecks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CommissionPayments_Id_TenantId",
                table: "CommissionPayments");

            migrationBuilder.DropIndex(
                name: "IX_CommissionPaymentAllocations_Id_CommissionEntryId_Commissio~",
                table: "CommissionPaymentAllocations");

            migrationBuilder.DropIndex(
                name: "IX_CommissionEntries_Id_TenantId",
                table: "CommissionEntries");

            migrationBuilder.DropIndex(
                name: "IX_Carriers_Id_TenantId",
                table: "Carriers");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Payments_Amount_Positive",
                table: "Payments",
                sql: "\"Amount\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CommissionPayments_Amount_Positive",
                table: "CommissionPayments",
                sql: "\"Amount\" > 0");

            migrationBuilder.CreateIndex(
                name: "IX_CommissionAllocationReversals_CommissionPaymentId",
                table: "CommissionAllocationReversals",
                column: "CommissionPaymentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Payments_Amount_Positive",
                table: "Payments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CommissionPayments_Amount_Positive",
                table: "CommissionPayments");

            migrationBuilder.DropIndex(
                name: "IX_CommissionAllocationReversals_CommissionPaymentId",
                table: "CommissionAllocationReversals");

            migrationBuilder.CreateIndex(
                name: "IX_CommissionPayments_Id_TenantId",
                table: "CommissionPayments",
                columns: new[] { "Id", "TenantId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CommissionPaymentAllocations_Id_CommissionEntryId_Commissio~",
                table: "CommissionPaymentAllocations",
                columns: new[] { "Id", "CommissionEntryId", "CommissionPaymentId", "TenantId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CommissionEntries_Id_TenantId",
                table: "CommissionEntries",
                columns: new[] { "Id", "TenantId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Carriers_Id_TenantId",
                table: "Carriers",
                columns: new[] { "Id", "TenantId" },
                unique: true);
        }
    }
}
