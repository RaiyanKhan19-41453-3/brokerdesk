using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BrokerDesk.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ProposalPolicyUniqueness : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Proposals_TenantId_QuotationId",
                table: "Proposals",
                columns: new[] { "TenantId", "QuotationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Policies_TenantId_ProposalId",
                table: "Policies",
                columns: new[] { "TenantId", "ProposalId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Proposals_TenantId_QuotationId",
                table: "Proposals");

            migrationBuilder.DropIndex(
                name: "IX_Policies_TenantId_ProposalId",
                table: "Policies");
        }
    }
}
