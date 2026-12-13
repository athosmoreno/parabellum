using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Parabellum.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialFoundationSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "public");

            migrationBuilder.CreateTable(
                name: "categories",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    flow_kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    monthly_budget = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_categories", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "config_changes",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    changed_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    setting_key = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    old_value_json = table.Column<string>(type: "jsonb", nullable: true),
                    new_value_json = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_config_changes", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "connections",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    pluggy_item_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    connector_name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    status = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    execution_status = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    last_pluggy_updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_synced_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    consent_expires_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error_code = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    last_error_message = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_connections", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "daily_summaries",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    reference_date = table.Column<DateOnly>(type: "date", nullable: false),
                    total_expenses = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    total_income = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    rendered_message = table.Column<string>(type: "text", nullable: false),
                    telegram_sent_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    notion_page_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_daily_summaries", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "installment_groups",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    normalized_merchant = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    installment_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    total_installments = table.Column<short>(type: "smallint", nullable: false),
                    first_installment_date = table.Column<DateOnly>(type: "date", nullable: false),
                    created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_installment_groups", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "notion_mappings",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    entity_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    local_entity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    notion_page_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    last_pushed_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_edited_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_notion_mappings", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "recurring_series",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    normalized_merchant = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    average_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    expected_day_of_month = table.Column<short>(type: "smallint", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    last_detected_date = table.Column<DateOnly>(type: "date", nullable: false),
                    created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_recurring_series", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "rules",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    rule_key = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    priority = table.Column<int>(type: "integer", nullable: false),
                    pattern = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    is_regex = table.Column<bool>(type: "boolean", nullable: false),
                    target_category_id = table.Column<Guid>(type: "uuid", nullable: true),
                    target_category_name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    force_recurring = table.Column<bool>(type: "boolean", nullable: false),
                    is_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_rules", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "settings",
                schema: "public",
                columns: table => new
                {
                    key = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    typed_value_json = table.Column<string>(type: "jsonb", nullable: false),
                    value_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_settings", x => x.key);
                });

            migrationBuilder.CreateTable(
                name: "sync_runs",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    trigger_source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    is_full_sync = table.Column<bool>(type: "boolean", nullable: false),
                    started_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    finished_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    items_processed = table.Column<int>(type: "integer", nullable: false),
                    accounts_processed = table.Column<int>(type: "integer", nullable: false),
                    bills_created = table.Column<int>(type: "integer", nullable: false),
                    bills_updated = table.Column<int>(type: "integer", nullable: false),
                    transactions_created = table.Column<int>(type: "integer", nullable: false),
                    transactions_updated = table.Column<int>(type: "integer", nullable: false),
                    notion_synced_count = table.Column<int>(type: "integer", nullable: false),
                    errors_json = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sync_runs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "accounts",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    pluggy_account_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    account_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    subtype = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    custom_alias = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    institution_name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    balance = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    credit_limit = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    available_credit_limit = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    currency_code = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    last_four_digits = table.Column<string>(type: "character varying(4)", maxLength: 4, nullable: true),
                    closing_day = table.Column<short>(type: "smallint", nullable: true),
                    due_day = table.Column<short>(type: "smallint", nullable: true),
                    current_balance_close_date = table.Column<DateOnly>(type: "date", nullable: true),
                    current_balance_due_date = table.Column<DateOnly>(type: "date", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_accounts", x => x.id);
                    table.ForeignKey(
                        name: "fk_accounts_connections_connection_id",
                        column: x => x.connection_id,
                        principalSchema: "public",
                        principalTable: "connections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "bills",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    pluggy_bill_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    total_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    minimum_payment_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    currency_code = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    closing_date = table.Column<DateOnly>(type: "date", nullable: true),
                    due_date = table.Column<DateOnly>(type: "date", nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bills", x => x.id);
                    table.ForeignKey(
                        name: "fk_bills_accounts_account_id",
                        column: x => x.account_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "transactions",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    bill_id = table.Column<Guid>(type: "uuid", nullable: true),
                    pluggy_transaction_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    dedup_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    business_date = table.Column<DateOnly>(type: "date", nullable: false),
                    occurred_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    original_description = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    normalized_merchant = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    signed_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    currency_code = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    pluggy_category = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    final_category_id = table.Column<Guid>(type: "uuid", nullable: true),
                    final_category_name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    category_source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    flow_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    installment_current = table.Column<short>(type: "smallint", nullable: true),
                    installment_total = table.Column<short>(type: "smallint", nullable: true),
                    installment_group_id = table.Column<Guid>(type: "uuid", nullable: true),
                    recurring_series_id = table.Column<Guid>(type: "uuid", nullable: true),
                    is_recurring = table.Column<bool>(type: "boolean", nullable: false),
                    notion_page_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_transactions", x => x.id);
                    table.ForeignKey(
                        name: "fk_transactions_accounts_account_id",
                        column: x => x.account_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_transactions_bills_bill_id",
                        column: x => x.bill_id,
                        principalSchema: "public",
                        principalTable: "bills",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_transactions_categories_final_category_id",
                        column: x => x.final_category_id,
                        principalSchema: "public",
                        principalTable: "categories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "ix_accounts_connection_id",
                schema: "public",
                table: "accounts",
                column: "connection_id");

            migrationBuilder.CreateIndex(
                name: "ux_accounts_pluggy_account_id",
                schema: "public",
                table: "accounts",
                column: "pluggy_account_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_bills_account_due_date",
                schema: "public",
                table: "bills",
                columns: new[] { "account_id", "due_date" });

            migrationBuilder.CreateIndex(
                name: "ux_bills_pluggy_bill_id",
                schema: "public",
                table: "bills",
                column: "pluggy_bill_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_categories_name",
                schema: "public",
                table: "categories",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_config_changes_changed_at",
                schema: "public",
                table: "config_changes",
                column: "changed_at_utc");

            migrationBuilder.CreateIndex(
                name: "ux_connections_pluggy_item_id",
                schema: "public",
                table: "connections",
                column: "pluggy_item_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_daily_summaries_reference_date",
                schema: "public",
                table: "daily_summaries",
                column: "reference_date",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_installment_groups_account_merchant",
                schema: "public",
                table: "installment_groups",
                columns: new[] { "account_id", "normalized_merchant" });

            migrationBuilder.CreateIndex(
                name: "ux_notion_mappings_entity",
                schema: "public",
                table: "notion_mappings",
                columns: new[] { "entity_type", "local_entity_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_notion_mappings_page_id",
                schema: "public",
                table: "notion_mappings",
                column: "notion_page_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_recurring_series_account_merchant",
                schema: "public",
                table: "recurring_series",
                columns: new[] { "account_id", "normalized_merchant" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_rules_rule_key",
                schema: "public",
                table: "rules",
                column: "rule_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sync_runs_started_at",
                schema: "public",
                table: "sync_runs",
                column: "started_at_utc");

            migrationBuilder.CreateIndex(
                name: "ix_transactions_account_dedup_date",
                schema: "public",
                table: "transactions",
                columns: new[] { "account_id", "dedup_hash", "business_date" });

            migrationBuilder.CreateIndex(
                name: "ix_transactions_bill_id",
                schema: "public",
                table: "transactions",
                column: "bill_id");

            migrationBuilder.CreateIndex(
                name: "ix_transactions_business_date",
                schema: "public",
                table: "transactions",
                column: "business_date");

            migrationBuilder.CreateIndex(
                name: "ix_transactions_final_category_id",
                schema: "public",
                table: "transactions",
                column: "final_category_id");

            migrationBuilder.CreateIndex(
                name: "ux_transactions_pluggy_tx_id",
                schema: "public",
                table: "transactions",
                column: "pluggy_transaction_id",
                unique: true);

            migrationBuilder.Sql(PostgresHardeningSql.ApplyViewsFunctionsAndRlsSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PostgresHardeningSql.DropViewsAndFunctionsSql);

            migrationBuilder.DropTable(
                name: "config_changes",
                schema: "public");

            migrationBuilder.DropTable(
                name: "daily_summaries",
                schema: "public");

            migrationBuilder.DropTable(
                name: "installment_groups",
                schema: "public");

            migrationBuilder.DropTable(
                name: "notion_mappings",
                schema: "public");

            migrationBuilder.DropTable(
                name: "recurring_series",
                schema: "public");

            migrationBuilder.DropTable(
                name: "rules",
                schema: "public");

            migrationBuilder.DropTable(
                name: "settings",
                schema: "public");

            migrationBuilder.DropTable(
                name: "sync_runs",
                schema: "public");

            migrationBuilder.DropTable(
                name: "transactions",
                schema: "public");

            migrationBuilder.DropTable(
                name: "bills",
                schema: "public");

            migrationBuilder.DropTable(
                name: "categories",
                schema: "public");

            migrationBuilder.DropTable(
                name: "accounts",
                schema: "public");

            migrationBuilder.DropTable(
                name: "connections",
                schema: "public");
        }
    }
}
