using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Parabellum.Application.Backup;
using Parabellum.Application.Configuration;
using Parabellum.Application.Pluggy;
using Parabellum.Application.Sync;
using Parabellum.Domain.Services;
using Parabellum.Infrastructure.Backup;
using Parabellum.Infrastructure.Configuration;
using Parabellum.Infrastructure.Persistence;
using Parabellum.Infrastructure.Pluggy;
using Parabellum.Infrastructure.Scheduling;
using Parabellum.Infrastructure.Sync;

namespace Parabellum.Infrastructure;

public interface IDatabaseMigrationRunner
{
    Task MigrateAsync(CancellationToken cancellationToken = default);
}

internal sealed class EfCoreDatabaseMigrationRunner(
    IOptions<DatabaseOptions> databaseOptions,
    ILogger<EfCoreDatabaseMigrationRunner> logger) : IDatabaseMigrationRunner
{
    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        var migrationConnectionString = databaseOptions.Value.ResolveMigrationConnectionString();
        if (string.IsNullOrWhiteSpace(migrationConnectionString))
        {
            throw new InvalidOperationException(
                "Database connection string is not configured. Set Database__ConnectionString or Database__DirectConnectionString.");
        }

        var optionsBuilder = new DbContextOptionsBuilder<ParabellumDbContext>();
        ConfigureNpgsql(optionsBuilder, migrationConnectionString);

        await using var db = new ParabellumDbContext(optionsBuilder.Options);
        logger.LogInformation("Applying pending EF Core PostgreSQL migrations...");
        await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Database schema migrations are up to date.");
    }

    internal static void ConfigureNpgsql(DbContextOptionsBuilder optionsBuilder, string connectionString)
    {
        optionsBuilder.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsHistoryTable("__ef_migrations_history", "public");
            npgsql.EnableRetryOnFailure(
                maxRetryCount: 3,
                maxRetryDelay: TimeSpan.FromSeconds(10),
                errorCodesToAdd: null);
        });
    }
}

public static class DependencyInjection
{
    public static IServiceCollection AddParabellumInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        bool registerBackgroundWorkers = true)
    {
        services.AddSingleton(TimeProvider.System);

        services.AddOptions<DatabaseOptions>()
            .Bind(configuration.GetSection(DatabaseOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<PluggyOptions>()
            .Bind(configuration.GetSection(PluggyOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<TelemetryOptions>()
            .Bind(configuration.GetSection(TelemetryOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<BackupOptions>()
            .Bind(configuration.GetSection(BackupOptions.SectionName));

        services.AddSingleton<IValidateOptions<DatabaseOptions>, DatabaseOptionsValidator>();
        services.AddSingleton<IValidateOptions<PluggyOptions>, PluggyOptionsValidator>();
        services.AddSingleton<IValidateOptions<TelemetryOptions>, TelemetryOptionsValidator>();

        services.AddSingleton<IExternalProcessRunner, SystemProcessRunner>();
        services.AddScoped<IDatabaseBackupService, PostgresBackupService>();

        services.AddDbContextFactory<ParabellumDbContext>((sp, optionsBuilder) =>
        {
            var dbOptions = sp.GetRequiredService<IOptions<DatabaseOptions>>().Value;
            var connectionString = !string.IsNullOrWhiteSpace(dbOptions.ConnectionString)
                ? dbOptions.ConnectionString
                : configuration.GetConnectionString("Database") ?? string.Empty;

            EfCoreDatabaseMigrationRunner.ConfigureNpgsql(optionsBuilder, connectionString);
        });

        services.AddScoped<IDatabaseMigrationRunner, EfCoreDatabaseMigrationRunner>();
        services.AddSingleton<ISyncRunHistoryReader, EfCoreSyncRunHistoryReader>();
        services.AddSingleton<IPluggySyncService, EfCorePluggySyncService>();
        services.AddScoped<ISystemStatusService, EfCoreSystemStatusService>();

        // Dedicated unauthenticated HttpClient for POST /auth to avoid recursive handler calls
        services.AddHttpClient(PluggyAuthTokenProvider.AuthHttpClientName, (sp, client) =>
        {
            var opts = sp.GetRequiredService<IOptions<PluggyOptions>>().Value;
            client.BaseAddress = EnsureTrailingSlash(opts.BaseUrl);
            client.Timeout = TimeSpan.FromSeconds(30);
        })
        .RemoveAllLoggers()
        .AddStandardResilienceHandler();

        services.AddSingleton<PluggyAuthTokenProvider>();
        services.AddTransient<PluggyAuthHandler>();

        services.AddHttpClient<IPluggyClient, PluggyHttpClient>((sp, client) =>
        {
            var opts = sp.GetRequiredService<IOptions<PluggyOptions>>().Value;
            client.BaseAddress = EnsureTrailingSlash(opts.BaseUrl);
            client.Timeout = TimeSpan.FromSeconds(90);
        })
        .RemoveAllLoggers()
        .AddHttpMessageHandler<PluggyAuthHandler>()
        .AddStandardResilienceHandler(resilience =>
        {
            resilience.Retry.MaxRetryAttempts = 3;
            resilience.Retry.BackoffType = Polly.DelayBackoffType.Exponential;
            resilience.Retry.UseJitter = true;
            resilience.Retry.ShouldRetryAfterHeader = true;
            // Do not intercept 401 inside outer resilience if PluggyAuthHandler needs to rotate the API key,
            // because PluggyAuthHandler sits inside or outside: placing PluggyAuthHandler BEFORE AddStandardResilienceHandler
            // means outer PluggyAuthHandler sees 401 after inner resilience retries transient 429/5xx!
            resilience.Retry.ShouldHandle = args => ValueTask.FromResult(
                args.Outcome.Exception is HttpRequestException or TimeoutException ||
                args.Outcome.Result?.StatusCode is
                    HttpStatusCode.RequestTimeout or
                    HttpStatusCode.TooManyRequests or
                    >= HttpStatusCode.InternalServerError);
        });

        if (registerBackgroundWorkers)
        {
            services.AddHostedService<WorkerHeartbeatService>();
            services.AddHostedService<PluggySyncBackgroundService>();
        }

        return services;
    }

    private static Uri EnsureTrailingSlash(string baseUrl)
    {
        var normalized = baseUrl.EndsWith('/') ? baseUrl : $"{baseUrl}/";
        return new Uri(normalized, UriKind.Absolute);
    }
}
