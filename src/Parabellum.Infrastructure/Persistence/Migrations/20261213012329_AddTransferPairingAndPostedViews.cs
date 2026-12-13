using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Parabellum.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTransferPairingAndPostedViews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "paired_transaction_id",
                schema: "public",
                table: "transactions",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_transactions_paired_transaction_id",
                schema: "public",
                table: "transactions",
                column: "paired_transaction_id");

            migrationBuilder.Sql(PostgresHardeningSql.ApplyViewsFunctionsAndRlsSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_transactions_paired_transaction_id",
                schema: "public",
                table: "transactions");

            migrationBuilder.DropColumn(
                name: "paired_transaction_id",
                schema: "public",
                table: "transactions");
        }
    }
}
