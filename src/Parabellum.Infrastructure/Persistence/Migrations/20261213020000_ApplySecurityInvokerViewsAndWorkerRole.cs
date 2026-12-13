using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Parabellum.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ApplySecurityInvokerViewsAndWorkerRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PostgresHardeningSql.ApplyViewsFunctionsAndRlsSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PostgresHardeningSql.DropViewsAndFunctionsSql);
        }
    }
}
