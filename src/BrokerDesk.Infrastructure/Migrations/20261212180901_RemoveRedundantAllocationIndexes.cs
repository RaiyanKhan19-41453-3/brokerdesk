using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BrokerDesk.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RemoveRedundantAllocationIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CommissionPaymentAllocations_CommissionEntryId",
                table: "CommissionPaymentAllocations");

            migrationBuilder.DropIndex(
                name: "IX_CommissionPaymentAllocations_CommissionPaymentId",
                table: "CommissionPaymentAllocations");

            migrationBuilder.DropIndex(
                name: "IX_CommissionAllocationReversals_AllocationId",
                table: "CommissionAllocationReversals");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_CommissionPaymentAllocations_CommissionEntryId",
                table: "CommissionPaymentAllocations",
                column: "CommissionEntryId");

            migrationBuilder.CreateIndex(
                name: "IX_CommissionPaymentAllocations_CommissionPaymentId",
                table: "CommissionPaymentAllocations",
                column: "CommissionPaymentId");

            migrationBuilder.CreateIndex(
                name: "IX_CommissionAllocationReversals_AllocationId",
                table: "CommissionAllocationReversals",
                column: "AllocationId");
        }
    }
}
