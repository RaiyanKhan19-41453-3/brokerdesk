using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BrokerDesk.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SecurityAndFinancialRemediation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<decimal>(
                name: "DefaultTaxRatePercent",
                table: "Tenants",
                type: "numeric(9,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)",
                oldPrecision: 18,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "TaxRatePercent",
                table: "QuotationOptions",
                type: "numeric(9,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)");

            migrationBuilder.AlterColumn<decimal>(
                name: "RatePerThousandOfSumInsured",
                table: "Products",
                type: "numeric(9,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)");

            migrationBuilder.AlterColumn<decimal>(
                name: "DefaultCommissionPercent",
                table: "Products",
                type: "numeric(9,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)");

            migrationBuilder.AlterColumn<decimal>(
                name: "DeductiblePercent",
                table: "Products",
                type: "numeric(9,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)");

            migrationBuilder.AddColumn<int>(
                name: "AttemptCount",
                table: "Notifications",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "ClaimToken",
                table: "Notifications",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastAttemptAtUtc",
                table: "Notifications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LeaseExpiresAtUtc",
                table: "Notifications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NextAttemptAtUtc",
                table: "Notifications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "RatePercent",
                table: "CommissionEntries",
                type: "numeric(9,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)");

            migrationBuilder.AddColumn<Guid>(
                name: "ReversesEntryId",
                table: "CommissionEntries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "Percent",
                table: "CommissionAgreements",
                type: "numeric(9,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)");

            migrationBuilder.CreateTable(
                name: "CommissionPaymentAllocations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CommissionPaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    CommissionEntryId = table.Column<Guid>(type: "uuid", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    CurrencyCode = table.Column<string>(type: "text", nullable: false),
                    ReversedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReversedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReversalReason = table.Column<string>(type: "text", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CommissionPaymentAllocations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CommissionPaymentAllocations_CommissionEntries_CommissionEn~",
                        column: x => x.CommissionEntryId,
                        principalTable: "CommissionEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CommissionPaymentAllocations_CommissionPayments_CommissionP~",
                        column: x => x.CommissionPaymentId,
                        principalTable: "CommissionPayments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TenantSequences",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SequenceName = table.Column<string>(type: "text", nullable: false),
                    NextValue = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TenantSequences", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_Status_NextAttemptAtUtc",
                table: "Notifications",
                columns: new[] { "Status", "NextAttemptAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_CommissionEntries_ReversesEntryId",
                table: "CommissionEntries",
                column: "ReversesEntryId");

            migrationBuilder.CreateIndex(
                name: "IX_CommissionPaymentAllocations_CommissionEntryId",
                table: "CommissionPaymentAllocations",
                column: "CommissionEntryId");

            migrationBuilder.CreateIndex(
                name: "IX_CommissionPaymentAllocations_CommissionPaymentId",
                table: "CommissionPaymentAllocations",
                column: "CommissionPaymentId");

            migrationBuilder.CreateIndex(
                name: "IX_TenantSequences_TenantId_SequenceName",
                table: "TenantSequences",
                columns: new[] { "TenantId", "SequenceName" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CommissionPaymentAllocations");

            migrationBuilder.DropTable(
                name: "TenantSequences");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_Status_NextAttemptAtUtc",
                table: "Notifications");

            migrationBuilder.DropIndex(
                name: "IX_CommissionEntries_ReversesEntryId",
                table: "CommissionEntries");

            migrationBuilder.DropColumn(
                name: "AttemptCount",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "ClaimToken",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "LastAttemptAtUtc",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "LeaseExpiresAtUtc",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "NextAttemptAtUtc",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "ReversesEntryId",
                table: "CommissionEntries");

            migrationBuilder.AlterColumn<decimal>(
                name: "DefaultTaxRatePercent",
                table: "Tenants",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(9,4)");

            migrationBuilder.AlterColumn<decimal>(
                name: "TaxRatePercent",
                table: "QuotationOptions",
                type: "numeric(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(9,4)");

            migrationBuilder.AlterColumn<decimal>(
                name: "RatePerThousandOfSumInsured",
                table: "Products",
                type: "numeric(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(9,4)");

            migrationBuilder.AlterColumn<decimal>(
                name: "DefaultCommissionPercent",
                table: "Products",
                type: "numeric(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(9,4)");

            migrationBuilder.AlterColumn<decimal>(
                name: "DeductiblePercent",
                table: "Products",
                type: "numeric(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(9,4)");

            migrationBuilder.AlterColumn<decimal>(
                name: "RatePercent",
                table: "CommissionEntries",
                type: "numeric(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(9,4)");

            migrationBuilder.AlterColumn<decimal>(
                name: "Percent",
                table: "CommissionAgreements",
                type: "numeric(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(9,4)");
        }
    }
}
