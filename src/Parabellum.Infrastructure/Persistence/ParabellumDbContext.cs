using Microsoft.EntityFrameworkCore;
using Parabellum.Domain.Entities;

namespace Parabellum.Infrastructure.Persistence;

public sealed class ParabellumDbContext(DbContextOptions<ParabellumDbContext> options) : DbContext(options)
{
    public DbSet<Connection> Connections => Set<Connection>();
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Bill> Bills => Set<Bill>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<CategorizationRule> Rules => Set<CategorizationRule>();
    public DbSet<InstallmentGroup> InstallmentGroups => Set<InstallmentGroup>();
    public DbSet<RecurringSeries> RecurringSeries => Set<RecurringSeries>();
    public DbSet<Transaction> Transactions => Set<Transaction>();
    public DbSet<SyncRun> SyncRuns => Set<SyncRun>();
    public DbSet<NotionMapping> NotionMappings => Set<NotionMapping>();
    public DbSet<DailySummary> DailySummaries => Set<DailySummary>();
    public DbSet<AppSetting> Settings => Set<AppSetting>();
    public DbSet<ConfigChange> ConfigChanges => Set<ConfigChange>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("public");

        ConfigureConnection(modelBuilder);
        ConfigureAccount(modelBuilder);
        ConfigureBill(modelBuilder);
        ConfigureCategoryAndRules(modelBuilder);
        ConfigureInstallmentsAndRecurrence(modelBuilder);
        ConfigureTransaction(modelBuilder);
        ConfigureOperationalTables(modelBuilder);

        modelBuilder.ApplySnakeCaseNames();
    }

    private static void ConfigureConnection(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<Connection>();
        entity.ToTable("connections");
        entity.HasKey(x => x.Id);
        entity.Property(x => x.PluggyItemId).HasMaxLength(64).IsRequired();
        entity.Property(x => x.ConnectorName).HasMaxLength(160).IsRequired();
        entity.Property(x => x.Status).HasMaxLength(64).IsRequired();
        entity.Property(x => x.ExecutionStatus).HasMaxLength(64);
        entity.Property(x => x.LastErrorCode).HasMaxLength(128);
        entity.Property(x => x.LastErrorMessage).HasMaxLength(512);
        entity.HasIndex(x => x.PluggyItemId).IsUnique().HasDatabaseName("ux_connections_pluggy_item_id");
    }

    private static void ConfigureAccount(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<Account>();
        entity.ToTable("accounts");
        entity.HasKey(x => x.Id);
        entity.Property(x => x.PluggyAccountId).HasMaxLength(64).IsRequired();
        entity.Property(x => x.AccountType).HasMaxLength(32).IsRequired();
        entity.Property(x => x.Subtype).HasMaxLength(64);
        entity.Property(x => x.Name).HasMaxLength(200).IsRequired();
        entity.Property(x => x.CustomAlias).HasMaxLength(160);
        entity.Property(x => x.InstitutionName).HasMaxLength(160).IsRequired();
        entity.Property(x => x.Balance).HasPrecision(18, 2);
        entity.Property(x => x.CreditLimit).HasPrecision(18, 2);
        entity.Property(x => x.AvailableCreditLimit).HasPrecision(18, 2);
        entity.Property(x => x.CurrencyCode).HasMaxLength(8).IsRequired();
        entity.Property(x => x.LastFourDigits).HasMaxLength(4);

        entity.HasIndex(x => x.PluggyAccountId).IsUnique().HasDatabaseName("ux_accounts_pluggy_account_id");
        entity.HasOne(x => x.Connection)
            .WithMany(x => x.Accounts)
            .HasForeignKey(x => x.ConnectionId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureBill(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<Bill>();
        entity.ToTable("bills");
        entity.HasKey(x => x.Id);
        entity.Property(x => x.PluggyBillId).HasMaxLength(64).IsRequired();
        entity.Property(x => x.TotalAmount).HasPrecision(18, 2);
        entity.Property(x => x.MinimumPaymentAmount).HasPrecision(18, 2);
        entity.Property(x => x.CurrencyCode).HasMaxLength(8).IsRequired();
        entity.Property(x => x.Status).HasMaxLength(32).IsRequired();

        entity.HasIndex(x => x.PluggyBillId).IsUnique().HasDatabaseName("ux_bills_pluggy_bill_id");
        entity.HasIndex(x => new { x.AccountId, x.DueDate }).HasDatabaseName("ix_bills_account_due_date");
        entity.HasOne(x => x.Account)
            .WithMany(x => x.Bills)
            .HasForeignKey(x => x.AccountId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureCategoryAndRules(ModelBuilder modelBuilder)
    {
        var category = modelBuilder.Entity<Category>();
        category.ToTable("categories");
        category.HasKey(x => x.Id);
        category.Property(x => x.Name).HasMaxLength(120).IsRequired();
        category.Property(x => x.FlowKind).HasMaxLength(32).IsRequired();
        category.Property(x => x.MonthlyBudget).HasPrecision(18, 2);
        category.HasIndex(x => x.Name).IsUnique().HasDatabaseName("ux_categories_name");

        var rule = modelBuilder.Entity<CategorizationRule>();
        rule.ToTable("rules");
        rule.HasKey(x => x.Id);
        rule.Property(x => x.RuleKey).HasMaxLength(120).IsRequired();
        rule.Property(x => x.Pattern).HasMaxLength(512).IsRequired();
        rule.Property(x => x.TargetCategoryName).HasMaxLength(120).IsRequired();
        rule.HasIndex(x => x.RuleKey).IsUnique().HasDatabaseName("ux_rules_rule_key");
    }

    private static void ConfigureInstallmentsAndRecurrence(ModelBuilder modelBuilder)
    {
        var installmentGroup = modelBuilder.Entity<InstallmentGroup>();
        installmentGroup.ToTable("installment_groups");
        installmentGroup.HasKey(x => x.Id);
        installmentGroup.Property(x => x.NormalizedMerchant).HasMaxLength(200).IsRequired();
        installmentGroup.Property(x => x.InstallmentAmount).HasPrecision(18, 2);
        installmentGroup.HasIndex(x => new { x.AccountId, x.NormalizedMerchant }).HasDatabaseName("ix_installment_groups_account_merchant");

        var recurring = modelBuilder.Entity<RecurringSeries>();
        recurring.ToTable("recurring_series");
        recurring.HasKey(x => x.Id);
        recurring.Property(x => x.NormalizedMerchant).HasMaxLength(200).IsRequired();
        recurring.Property(x => x.AverageAmount).HasPrecision(18, 2);
        recurring.HasIndex(x => new { x.AccountId, x.NormalizedMerchant }).IsUnique().HasDatabaseName("ux_recurring_series_account_merchant");
    }

    private static void ConfigureTransaction(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<Transaction>();
        entity.ToTable("transactions");
        entity.HasKey(x => x.Id);
        entity.Property(x => x.PluggyTransactionId).HasMaxLength(64).IsRequired();
        entity.Property(x => x.DedupHash).HasMaxLength(64).IsRequired();
        entity.Property(x => x.OriginalDescription).HasMaxLength(512).IsRequired();
        entity.Property(x => x.NormalizedMerchant).HasMaxLength(200).IsRequired();
        entity.Property(x => x.SignedAmount).HasPrecision(18, 2);
        entity.Property(x => x.CurrencyCode).HasMaxLength(8).IsRequired();
        entity.Property(x => x.PluggyCategory).HasMaxLength(160);
        entity.Property(x => x.FinalCategoryName).HasMaxLength(120).IsRequired();
        entity.Property(x => x.CategorySource).HasMaxLength(32).IsRequired();
        entity.Property(x => x.FlowType).HasMaxLength(32).IsRequired();
        entity.Property(x => x.Status).HasMaxLength(32).IsRequired();
        entity.Property(x => x.NotionPageId).HasMaxLength(64);

        entity.HasIndex(x => x.PluggyTransactionId).IsUnique().HasDatabaseName("ux_transactions_pluggy_tx_id");
        entity.HasIndex(x => new { x.AccountId, x.DedupHash, x.BusinessDate }).HasDatabaseName("ix_transactions_account_dedup_date");
        entity.HasIndex(x => x.BusinessDate).HasDatabaseName("ix_transactions_business_date");
        entity.HasIndex(x => x.PairedTransactionId).HasDatabaseName("ix_transactions_paired_transaction_id");

        entity.HasOne(x => x.Account)
            .WithMany(x => x.Transactions)
            .HasForeignKey(x => x.AccountId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne(x => x.Bill)
            .WithMany(x => x.Transactions)
            .HasForeignKey(x => x.BillId)
            .OnDelete(DeleteBehavior.SetNull);

        entity.HasOne(x => x.FinalCategory)
            .WithMany()
            .HasForeignKey(x => x.FinalCategoryId)
            .OnDelete(DeleteBehavior.SetNull);
    }

    private static void ConfigureOperationalTables(ModelBuilder modelBuilder)
    {
        var syncRun = modelBuilder.Entity<SyncRun>();
        syncRun.ToTable("sync_runs");
        syncRun.HasKey(x => x.Id);
        syncRun.Property(x => x.TriggerSource).HasMaxLength(32).IsRequired();
        syncRun.Property(x => x.Status).HasMaxLength(32).IsRequired();
        syncRun.Property(x => x.ErrorsJson).HasColumnType("jsonb");
        syncRun.HasIndex(x => x.StartedAtUtc).HasDatabaseName("ix_sync_runs_started_at");

        var mapping = modelBuilder.Entity<NotionMapping>();
        mapping.ToTable("notion_mappings");
        mapping.HasKey(x => x.Id);
        mapping.Property(x => x.EntityType).HasMaxLength(32).IsRequired();
        mapping.Property(x => x.NotionPageId).HasMaxLength(64).IsRequired();
        mapping.Property(x => x.ContentHash).HasMaxLength(64).IsRequired();
        mapping.HasIndex(x => new { x.EntityType, x.LocalEntityId }).IsUnique().HasDatabaseName("ux_notion_mappings_entity");
        mapping.HasIndex(x => x.NotionPageId).IsUnique().HasDatabaseName("ux_notion_mappings_page_id");

        var summary = modelBuilder.Entity<DailySummary>();
        summary.ToTable("daily_summaries");
        summary.HasKey(x => x.Id);
        summary.Property(x => x.TotalExpenses).HasPrecision(18, 2);
        summary.Property(x => x.TotalIncome).HasPrecision(18, 2);
        summary.Property(x => x.NotionPageId).HasMaxLength(64);
        summary.HasIndex(x => x.ReferenceDate).IsUnique().HasDatabaseName("ux_daily_summaries_reference_date");

        var setting = modelBuilder.Entity<AppSetting>();
        setting.ToTable("settings");
        setting.HasKey(x => x.Key);
        setting.Property(x => x.Key).HasMaxLength(120);
        setting.Property(x => x.TypedValueJson).HasColumnType("jsonb").IsRequired();
        setting.Property(x => x.ValueType).HasMaxLength(32).IsRequired();
        setting.Property(x => x.UpdatedBy).HasMaxLength(64).IsRequired();

        var change = modelBuilder.Entity<ConfigChange>();
        change.ToTable("config_changes");
        change.HasKey(x => x.Id);
        change.Property(x => x.Source).HasMaxLength(32).IsRequired();
        change.Property(x => x.SettingKey).HasMaxLength(120).IsRequired();
        change.Property(x => x.OldValueJson).HasColumnType("jsonb");
        change.Property(x => x.NewValueJson).HasColumnType("jsonb").IsRequired();
        change.HasIndex(x => x.ChangedAtUtc).HasDatabaseName("ix_config_changes_changed_at");
    }
}
