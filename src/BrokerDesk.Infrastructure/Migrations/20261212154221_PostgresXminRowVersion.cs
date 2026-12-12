using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BrokerDesk.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class PostgresXminRowVersion : Migration
    {
        /// <summary>
        /// Hand-adjusted from the scaffolded diff: PostgreSQL's xmin is a SYSTEM column that
        /// exists on every table and cannot be created as a regular column (the scaffolder's
        /// AddColumn "xmin" operations would fail with 'column name "xmin" conflicts with a
        /// system column name'). The EF model maps a shadow uint property named "xmin" with
        /// IsRowVersion() to that system column at runtime; the only physical schema change
        /// needed is dropping the obsolete static bytea RowVersion columns.
        /// </summary>
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RowVersion",
                table: "Policies");

            migrationBuilder.DropColumn(
                name: "RowVersion",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "RowVersion",
                table: "CommissionEntries");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "RowVersion",
                table: "Policies",
                type: "bytea",
                rowVersion: true,
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "RowVersion",
                table: "Payments",
                type: "bytea",
                rowVersion: true,
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "RowVersion",
                table: "CommissionEntries",
                type: "bytea",
                rowVersion: true,
                nullable: true);
        }
    }
}
