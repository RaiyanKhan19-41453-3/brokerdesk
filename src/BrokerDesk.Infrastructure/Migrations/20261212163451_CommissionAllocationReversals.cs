using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BrokerDesk.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CommissionAllocationReversals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CommissionAllocationReversals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AllocationId = table.Column<Guid>(type: "uuid", nullable: false),
                    CommissionEntryId = table.Column<Guid>(type: "uuid", nullable: false),
                    CommissionPaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    CurrencyCode = table.Column<string>(type: "text", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: true),
                    ReversedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CommissionAllocationReversals", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CommissionAllocationReversals_CommissionPaymentAllocations_~",
                        column: x => x.AllocationId,
                        principalTable: "CommissionPaymentAllocations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CommissionAllocationReversals_AllocationId",
                table: "CommissionAllocationReversals",
                column: "AllocationId");

            migrationBuilder.CreateIndex(
                name: "IX_CommissionAllocationReversals_CommissionEntryId",
                table: "CommissionAllocationReversals",
                column: "CommissionEntryId");

            // Normalize legacy full-allocation reversals (ReversedAtUtc flag, pre-dating reversal
            // records) into append-only reversal rows so net-allocation math (allocations minus
            // reversal records) remains correct for historical data.
            migrationBuilder.Sql(@"
                INSERT INTO ""CommissionAllocationReversals""
                    (""Id"", ""AllocationId"", ""CommissionEntryId"", ""CommissionPaymentId"", ""Amount"", ""CurrencyCode"", ""Reason"", ""ReversedByUserId"", ""CreatedAtUtc"", ""UpdatedAtUtc"", ""TenantId"")
                SELECT gen_random_uuid(), a.""Id"", a.""CommissionEntryId"", a.""CommissionPaymentId"", a.""Amount"", a.""CurrencyCode"",
                       COALESCE(a.""ReversalReason"", 'Legacy full allocation reversal (migrated)'), a.""ReversedByUserId"",
                       COALESCE(a.""ReversedAtUtc"", NOW()), NULL, a.""TenantId""
                FROM ""CommissionPaymentAllocations"" a
                WHERE a.""ReversedAtUtc"" IS NOT NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CommissionAllocationReversals");
        }
    }
}
