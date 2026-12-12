using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BrokerDesk.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AllocationIntegrityConstraints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_CommissionAllocationReversals_CommissionPaymentAllocations_~",
                table: "CommissionAllocationReversals");

            migrationBuilder.DropForeignKey(
                name: "FK_CommissionPaymentAllocations_CommissionEntries_CommissionEn~",
                table: "CommissionPaymentAllocations");

            migrationBuilder.DropForeignKey(
                name: "FK_CommissionPaymentAllocations_CommissionPayments_CommissionP~",
                table: "CommissionPaymentAllocations");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_CommissionPayments_Id_TenantId",
                table: "CommissionPayments",
                columns: new[] { "Id", "TenantId" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_CommissionPaymentAllocations_Id_CommissionEntryId_Commissio~",
                table: "CommissionPaymentAllocations",
                columns: new[] { "Id", "CommissionEntryId", "CommissionPaymentId", "TenantId" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_CommissionEntries_Id_TenantId",
                table: "CommissionEntries",
                columns: new[] { "Id", "TenantId" });

            migrationBuilder.CreateIndex(
                name: "IX_CommissionPayments_Id_TenantId",
                table: "CommissionPayments",
                columns: new[] { "Id", "TenantId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CommissionPaymentAllocations_CommissionEntryId_TenantId",
                table: "CommissionPaymentAllocations",
                columns: new[] { "CommissionEntryId", "TenantId" });

            migrationBuilder.CreateIndex(
                name: "IX_CommissionPaymentAllocations_CommissionPaymentId_TenantId",
                table: "CommissionPaymentAllocations",
                columns: new[] { "CommissionPaymentId", "TenantId" });

            migrationBuilder.CreateIndex(
                name: "IX_CommissionPaymentAllocations_Id_CommissionEntryId_Commissio~",
                table: "CommissionPaymentAllocations",
                columns: new[] { "Id", "CommissionEntryId", "CommissionPaymentId", "TenantId" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Allocations_Amount_Positive",
                table: "CommissionPaymentAllocations",
                sql: "\"Amount\" > 0");

            migrationBuilder.CreateIndex(
                name: "IX_CommissionEntries_Id_TenantId",
                table: "CommissionEntries",
                columns: new[] { "Id", "TenantId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CommissionAllocationReversals_AllocationId_CommissionEntryI~",
                table: "CommissionAllocationReversals",
                columns: new[] { "AllocationId", "CommissionEntryId", "CommissionPaymentId", "TenantId" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_Reversals_Amount_Positive",
                table: "CommissionAllocationReversals",
                sql: "\"Amount\" > 0");

            migrationBuilder.AddForeignKey(
                name: "FK_CommissionAllocationReversals_CommissionPaymentAllocations_~",
                table: "CommissionAllocationReversals",
                columns: new[] { "AllocationId", "CommissionEntryId", "CommissionPaymentId", "TenantId" },
                principalTable: "CommissionPaymentAllocations",
                principalColumns: new[] { "Id", "CommissionEntryId", "CommissionPaymentId", "TenantId" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CommissionPaymentAllocations_CommissionEntries_CommissionEn~",
                table: "CommissionPaymentAllocations",
                columns: new[] { "CommissionEntryId", "TenantId" },
                principalTable: "CommissionEntries",
                principalColumns: new[] { "Id", "TenantId" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CommissionPaymentAllocations_CommissionPayments_CommissionP~",
                table: "CommissionPaymentAllocations",
                columns: new[] { "CommissionPaymentId", "TenantId" },
                principalTable: "CommissionPayments",
                principalColumns: new[] { "Id", "TenantId" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_CommissionAllocationReversals_CommissionPaymentAllocations_~",
                table: "CommissionAllocationReversals");

            migrationBuilder.DropForeignKey(
                name: "FK_CommissionPaymentAllocations_CommissionEntries_CommissionEn~",
                table: "CommissionPaymentAllocations");

            migrationBuilder.DropForeignKey(
                name: "FK_CommissionPaymentAllocations_CommissionPayments_CommissionP~",
                table: "CommissionPaymentAllocations");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_CommissionPayments_Id_TenantId",
                table: "CommissionPayments");

            migrationBuilder.DropIndex(
                name: "IX_CommissionPayments_Id_TenantId",
                table: "CommissionPayments");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_CommissionPaymentAllocations_Id_CommissionEntryId_Commissio~",
                table: "CommissionPaymentAllocations");

            migrationBuilder.DropIndex(
                name: "IX_CommissionPaymentAllocations_CommissionEntryId_TenantId",
                table: "CommissionPaymentAllocations");

            migrationBuilder.DropIndex(
                name: "IX_CommissionPaymentAllocations_CommissionPaymentId_TenantId",
                table: "CommissionPaymentAllocations");

            migrationBuilder.DropIndex(
                name: "IX_CommissionPaymentAllocations_Id_CommissionEntryId_Commissio~",
                table: "CommissionPaymentAllocations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Allocations_Amount_Positive",
                table: "CommissionPaymentAllocations");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_CommissionEntries_Id_TenantId",
                table: "CommissionEntries");

            migrationBuilder.DropIndex(
                name: "IX_CommissionEntries_Id_TenantId",
                table: "CommissionEntries");

            migrationBuilder.DropIndex(
                name: "IX_CommissionAllocationReversals_AllocationId_CommissionEntryI~",
                table: "CommissionAllocationReversals");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Reversals_Amount_Positive",
                table: "CommissionAllocationReversals");

            migrationBuilder.AddForeignKey(
                name: "FK_CommissionAllocationReversals_CommissionPaymentAllocations_~",
                table: "CommissionAllocationReversals",
                column: "AllocationId",
                principalTable: "CommissionPaymentAllocations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CommissionPaymentAllocations_CommissionEntries_CommissionEn~",
                table: "CommissionPaymentAllocations",
                column: "CommissionEntryId",
                principalTable: "CommissionEntries",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CommissionPaymentAllocations_CommissionPayments_CommissionP~",
                table: "CommissionPaymentAllocations",
                column: "CommissionPaymentId",
                principalTable: "CommissionPayments",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
