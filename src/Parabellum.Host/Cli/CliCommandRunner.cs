using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Parabellum.Application.Backup;
using Parabellum.Application.Configuration;
using Parabellum.Application.Sync;
using Parabellum.Domain.Services;
using Parabellum.Infrastructure;

namespace Parabellum.Host.Cli;

public static class CliExitCodes
{
    public const int Success = 0;
    public const int RuntimeError = 1;
    public const int InvalidArgumentsOrConfiguration = 2;
    public const int LockContended = 3;
    public const int PartialSuccess = 4;
}

public sealed class CliCommandRunner(IServiceProvider services)
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    public async Task<int> ExecuteAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken = default)
    {
        if (args.Length == 0)
        {
            PrintUsage(stdout);
            return CliExitCodes.InvalidArgumentsOrConfiguration;
        }

        var primary = args[0].Trim().ToLowerInvariant();
        if (primary is "-h" or "--help" or "help" or "ajuda")
        {
            PrintUsage(stdout);
            return CliExitCodes.Success;
        }

        try
        {
            return primary switch
            {
                "sync" => await HandleSyncAsync(args[1..], stdout, stderr, cancellationToken).ConfigureAwait(false),
                "status" => await HandleStatusAsync(stdout, cancellationToken).ConfigureAwait(false),
                "db" => await HandleDatabaseAsync(args[1..], stdout, stderr, cancellationToken).ConfigureAwait(false),
                "config" => HandleConfig(args[1..], stdout, stderr),
                "backup" => await HandleBackupAsync(args[1..], stdout, stderr, cancellationToken).ConfigureAwait(false),
                "notion" or "telegram" or "report" or "rules" => HandleUpcomingPhaseStub(primary, args[1..], stdout),
                _ => HandleUnknownCommand(primary, stdout, stderr)
            };
        }
        catch (OptionsValidationException ex)
        {
            await stderr.WriteLineAsync($"Erro de configuração: {SensitiveDataRedactor.Redact(string.Join("; ", ex.Failures))}").ConfigureAwait(false);
            return CliExitCodes.InvalidArgumentsOrConfiguration;
        }
        catch (SyncAlreadyRunningException ex)
        {
            await stderr.WriteLineAsync($"Sincronização já em andamento: {SensitiveDataRedactor.Redact(ex.Message)}").ConfigureAwait(false);
            return CliExitCodes.LockContended;
        }
        catch (InvalidOperationException ex)
        {
            await stderr.WriteLineAsync($"Erro operacional: {SensitiveDataRedactor.Redact(ex.Message)}").ConfigureAwait(false);
            return CliExitCodes.RuntimeError;
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync($"Falha na execução: {SensitiveDataRedactor.Redact(ex.Message)}").ConfigureAwait(false);
            return CliExitCodes.RuntimeError;
        }
    }

    private async Task<int> HandleSyncAsync(
        string[] subArgs,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        var fullHistory = false;
        var skipMigrate = false;

        foreach (var flag in subArgs)
        {
            switch (flag.Trim().ToLowerInvariant())
            {
                case "--full":
                    fullHistory = true;
                    break;
                case "--no-migrate":
                    skipMigrate = true;
                    break;
                default:
                    await stderr.WriteLineAsync($"Opção desconhecida para 'sync': {flag}").ConfigureAwait(false);
                    return CliExitCodes.InvalidArgumentsOrConfiguration;
            }
        }

        await using var scope = services.CreateAsyncScope();

        if (!skipMigrate)
        {
            var dbOptions = scope.ServiceProvider.GetRequiredService<IOptions<DatabaseOptions>>().Value;
            if (dbOptions.AutoMigrateOnStartup)
            {
                var migrator = scope.ServiceProvider.GetRequiredService<IDatabaseMigrationRunner>();
                await migrator.MigrateAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        var syncService = scope.ServiceProvider.GetRequiredService<IPluggySyncService>();
        var result = await syncService
            .SynchronizeAsync(new SyncRequest("cli", FullHistory: fullHistory), cancellationToken)
            .ConfigureAwait(false);

        var finishedSp = BrazilTime.ToSaoPaulo(result.FinishedAtUtc);
        var durationSeconds = (result.FinishedAtUtc - result.StartedAtUtc).TotalSeconds;

        await stdout.WriteLineAsync("=== Sincronização Pluggy Concluída ===").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Execução (sync_run_id): {result.SyncRunId}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Modo:                   {(fullHistory ? "Histórico completo (--full)" : "Incremental")}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Status:                 {result.Status}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Finalizado em (SP):     {finishedSp:dd/MM/yyyy HH:mm:ss zzz}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Duração:                {durationSeconds.ToString("0.00", PtBr)} s").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Conexões processadas:   {result.ItemsProcessed}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Contas/Cartões lidos:   {result.AccountsProcessed}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Faturas (novas/atual.): {result.BillsCreated} / {result.BillsUpdated}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Transações (novas/at.): {result.TransactionsCreated} / {result.TransactionsUpdated}").ConfigureAwait(false);

        if (result.WarningsAndErrors.Count > 0)
        {
            await stderr.WriteLineAsync("Avisos/Erros:").ConfigureAwait(false);
            foreach (var err in result.WarningsAndErrors)
            {
                await stderr.WriteLineAsync($"  - {err}").ConfigureAwait(false);
            }
        }

        return result.Status.ToLowerInvariant() switch
        {
            "succeeded" => CliExitCodes.Success,
            "partial" => CliExitCodes.PartialSuccess,
            _ => CliExitCodes.RuntimeError
        };
    }

    private async Task<int> HandleStatusAsync(TextWriter stdout, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var statusService = scope.ServiceProvider.GetRequiredService<ISystemStatusService>();
        var report = await statusService.GetStatusAsync(cancellationToken).ConfigureAwait(false);

        var generatedSp = BrazilTime.ToSaoPaulo(report.GeneratedAtUtc);
        await stdout.WriteLineAsync("=== Status do Parabellum ===").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Consultado em (SP):     {generatedSp:dd/MM/yyyy HH:mm:ss zzz}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Última sync com êxito:  {FormatSaoPauloTimestamp(report.LastSuccessfulSyncAtUtc)}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Status da última sync:  {report.LastSyncStatus ?? "nenhuma execução registrada"}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Totais no Supabase:     {report.TotalAccounts} conta(s), {report.TotalBills} fatura(s), {report.TotalTransactions} transação(ões)").ConfigureAwait(false);

        if (report.DatabaseSizeBytes.HasValue)
        {
            var sizeMb = report.DatabaseSizeBytes.Value / (1024d * 1024d);
            await stdout.WriteLineAsync(
                $"Tamanho do banco:       {sizeMb.ToString("0.00", PtBr)} MB / 500,00 MB ({report.DatabaseFreeTierUsagePercent?.ToString("0.00", PtBr)}%)").ConfigureAwait(false);
        }

        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync($"Conexões Meu Pluggy ({report.Connections.Count}/{PluggyOptions.MeuPluggyMaxConnections}):").ConfigureAwait(false);

        if (report.Connections.Count == 0)
        {
            await stdout.WriteLineAsync("  Nenhuma conexão sincronizada até o momento. Execute 'sync'.").ConfigureAwait(false);
        }
        else
        {
            foreach (var conn in report.Connections)
            {
                var consentInfo = conn.DaysUntilConsentExpiry.HasValue
                    ? $"expira em {conn.DaysUntilConsentExpiry.Value} dia(s) ({FormatSaoPauloTimestamp(conn.ConsentExpiresAtUtc)})"
                    : "sem data de expiração reportada";
                var errorInfo = string.IsNullOrWhiteSpace(conn.LastErrorCode) ? string.Empty : $" [ERRO: {conn.LastErrorCode}]";

                await stdout.WriteLineAsync(
                    $"  - {conn.ConnectorName} ({conn.MaskedItemId}): status={conn.Status}, contas={conn.AccountsCount}, última atualização Pluggy={FormatSaoPauloTimestamp(conn.LastPluggyUpdatedAtUtc)}, consentimento={consentInfo}{errorInfo}")
                    .ConfigureAwait(false);
            }
        }

        return CliExitCodes.Success;
    }

    private async Task<int> HandleDatabaseAsync(
        string[] subArgs,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        if (subArgs.Length == 1 && string.Equals(subArgs[0], "migrate", StringComparison.OrdinalIgnoreCase))
        {
            await using var scope = services.CreateAsyncScope();
            var migrator = scope.ServiceProvider.GetRequiredService<IDatabaseMigrationRunner>();
            await migrator.MigrateAsync(cancellationToken).ConfigureAwait(false);
            await stdout.WriteLineAsync("Migrações do banco Supabase Postgres aplicadas com sucesso (incluindo views SQL e RLS deny-all).").ConfigureAwait(false);
            return CliExitCodes.Success;
        }

        await stderr.WriteLineAsync("Uso esperado: db migrate").ConfigureAwait(false);
        return CliExitCodes.InvalidArgumentsOrConfiguration;
    }

    private async Task<int> HandleBackupAsync(
        string[] subArgs,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        string? outputPath = null;
        string? recipient = null;
        string? toolOverride = null;

        for (var i = 0; i < subArgs.Length; i++)
        {
            var arg = subArgs[i].Trim();
            switch (arg.ToLowerInvariant())
            {
                case "--output" or "-o":
                    if (i + 1 >= subArgs.Length || string.IsNullOrWhiteSpace(subArgs[i + 1]))
                    {
                        await stderr.WriteLineAsync("Uso esperado: backup [--output <caminho>] [--recipient <chave-age>] [--gpg]").ConfigureAwait(false);
                        return CliExitCodes.InvalidArgumentsOrConfiguration;
                    }

                    outputPath = subArgs[++i];
                    break;
                case "--recipient" or "-r":
                    if (i + 1 >= subArgs.Length || string.IsNullOrWhiteSpace(subArgs[i + 1]))
                    {
                        await stderr.WriteLineAsync("Uso esperado: backup [--output <caminho>] [--recipient <chave-age>] [--gpg]").ConfigureAwait(false);
                        return CliExitCodes.InvalidArgumentsOrConfiguration;
                    }

                    recipient = subArgs[++i];
                    break;
                case "--gpg":
                    toolOverride = "gpg";
                    break;
                default:
                    await stderr.WriteLineAsync($"Opção desconhecida para 'backup': {arg}").ConfigureAwait(false);
                    return CliExitCodes.InvalidArgumentsOrConfiguration;
            }
        }

        await using var scope = services.CreateAsyncScope();
        var backupService = scope.ServiceProvider.GetRequiredService<IDatabaseBackupService>();
        var result = await backupService.CreateBackupAsync(
            new BackupRequest(outputPath, recipient, toolOverride),
            cancellationToken).ConfigureAwait(false);

        var createdSp = BrazilTime.ToSaoPaulo(result.CreatedAtUtc);
        await stdout.WriteLineAsync("=== Backup Lógico Criptografado Concluído ===").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Arquivo:        {result.FilePath}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Ferramenta:     {result.EncryptionTool}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Tamanho:        {result.SizeBytes} bytes").ConfigureAwait(false);
        await stdout.WriteLineAsync($"SHA-256:        {result.Sha256Hex}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Gerado em (SP): {createdSp:dd/MM/yyyy HH:mm:ss zzz}").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    private int HandleConfig(string[] subArgs, TextWriter stdout, TextWriter stderr)
    {
        var action = subArgs.Length > 0 ? subArgs[0].Trim().ToLowerInvariant() : "show";

        switch (action)
        {
            case "show":
                var config = services.GetService<IConfiguration>();
                var pluggyShow = config?.GetSection(PluggyOptions.SectionName).Get<PluggyOptions>()
                                 ?? services.GetRequiredService<IOptions<PluggyOptions>>().Value;
                var dbShow = config?.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>()
                             ?? services.GetRequiredService<IOptions<DatabaseOptions>>().Value;
                var telemetryShow = config?.GetSection(TelemetryOptions.SectionName).Get<TelemetryOptions>()
                                    ?? services.GetRequiredService<IOptions<TelemetryOptions>>().Value;
                var backupShow = config?.GetSection(BackupOptions.SectionName).Get<BackupOptions>()
                                 ?? new BackupOptions();
                var items = pluggyShow.GetDistinctItemIds();

                stdout.WriteLine("=== Configuração Ativa (segredos mascarados) ===");
                stdout.WriteLine($"Fuso horário:               {telemetryShow.TimeZoneId}");
                stdout.WriteLine($"Pluggy BaseUrl:             {pluggyShow.BaseUrl}");
                stdout.WriteLine($"Pluggy Credenciais:         {(!string.IsNullOrWhiteSpace(pluggyShow.ClientId) && !string.IsNullOrWhiteSpace(pluggyShow.ClientSecret) ? "configuradas" : "AUSENTES")}");
                stdout.WriteLine($"Pluggy ItemIds ({items.Count}/{PluggyOptions.MeuPluggyMaxConnections}):       {(items.Count == 0 ? "nenhum" : string.Join(", ", items.Select(SensitiveDataRedactor.MaskIdentifier)))}");
                stdout.WriteLine($"Pluggy Cron Agendado:       {pluggyShow.SyncCron} (ativo={pluggyShow.EnableScheduledSync})");
                stdout.WriteLine($"Janela incremental:         {pluggyShow.IncrementalLookbackDays} dias");
                stdout.WriteLine($"Retenção de sync_runs:      {dbShow.SyncRunRetentionDays} dias");
                stdout.WriteLine($"AutoMigrateOnStartup:       {dbShow.AutoMigrateOnStartup}");
                stdout.WriteLine($"Backup (ferramenta/dir):    {backupShow.EncryptionTool} -> {backupShow.OutputDirectory}");
                stdout.WriteLine($"OTLP Endpoint:              {(string.IsNullOrWhiteSpace(telemetryShow.OtlpEndpoint) ? "desativado (apenas JSON stdout)" : telemetryShow.OtlpEndpoint)}");
                return CliExitCodes.Success;

            case "validate":
                var failures = new List<string>();
                var db = ResolveOrCollectFailures<DatabaseOptions>(failures);
                var pluggy = ResolveOrCollectFailures<PluggyOptions>(failures);
                _ = ResolveOrCollectFailures<TelemetryOptions>(failures);

                if (db is not null && string.IsNullOrWhiteSpace(db.ConnectionString))
                {
                    failures.Add("Database:ConnectionString não informada.");
                }

                if (pluggy is not null)
                {
                    if (string.IsNullOrWhiteSpace(pluggy.ClientId) || string.IsNullOrWhiteSpace(pluggy.ClientSecret))
                    {
                        failures.Add("Pluggy:ClientId e Pluggy:ClientSecret são obrigatórios.");
                    }

                    var validatedItems = pluggy.GetDistinctItemIds();
                    if (validatedItems.Count is 0 or > PluggyOptions.MeuPluggyMaxConnections)
                    {
                        failures.Add($"Informe entre 1 e {PluggyOptions.MeuPluggyMaxConnections} itemIds do Meu Pluggy.");
                    }
                }

                if (failures.Count > 0)
                {
                    stderr.WriteLine($"Configuração inválida: {SensitiveDataRedactor.Redact(string.Join("; ", failures.Distinct(StringComparer.Ordinal)))}");
                    return CliExitCodes.InvalidArgumentsOrConfiguration;
                }

                stdout.WriteLine("Configuração validada com sucesso.");
                return CliExitCodes.Success;

            default:
                stderr.WriteLine("Uso esperado: config show | config validate");
                return CliExitCodes.InvalidArgumentsOrConfiguration;
        }
    }

    private T? ResolveOrCollectFailures<T>(List<string> failures) where T : class
    {
        try
        {
            return services.GetRequiredService<IOptions<T>>().Value;
        }
        catch (OptionsValidationException ex)
        {
            failures.AddRange(ex.Failures);
            return null;
        }
    }

    private static int HandleUpcomingPhaseStub(string primary, string[] subArgs, TextWriter stdout)
    {
        var fullCommand = subArgs.Length > 0 ? $"{primary} {string.Join(' ', subArgs)}" : primary;
        stdout.WriteLine($"O comando '{fullCommand}' está previsto para as próximas fases do plano (Fase 2: Notion, Fase 3: Telegram, Fase 4: Inteligência, Fase 5: Robustez).");
        return CliExitCodes.Success;
    }

    private static int HandleUnknownCommand(string primary, TextWriter stdout, TextWriter stderr)
    {
        stderr.WriteLine($"Comando desconhecido: '{primary}'.");
        PrintUsage(stdout);
        return CliExitCodes.InvalidArgumentsOrConfiguration;
    }

    private static string FormatSaoPauloTimestamp(DateTimeOffset? timestampUtc)
        => timestampUtc.HasValue
            ? $"{BrazilTime.ToSaoPaulo(timestampUtc.Value):dd/MM/yyyy HH:mm:ss zzz}"
            : "n/d";

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("Parabellum — Gerenciador Financeiro Pessoal (.NET 10 Worker & CLI)");
        writer.WriteLine();
        writer.WriteLine("Uso:");
        writer.WriteLine("  dotnet Parabellum.Host.dll                 Inicia o Worker em segundo plano (agendador)");
        writer.WriteLine("  dotnet Parabellum.Host.dll db migrate      Aplica migrações EF Core, views SQL e RLS no Supabase");
        writer.WriteLine("  dotnet Parabellum.Host.dll sync            Executa sincronização incremental com Meu Pluggy");
        writer.WriteLine("  dotnet Parabellum.Host.dll sync --full       Importa todo o histórico disponível das contas");
        writer.WriteLine("  dotnet Parabellum.Host.dll sync --no-migrate Pula AutoMigrateOnStartup nesta execução");
        writer.WriteLine("  dotnet Parabellum.Host.dll status          Exibe saúde das conexões, consentimento e uso do banco");
        writer.WriteLine("  dotnet Parabellum.Host.dll backup          Gera dump lógico comprimido e criptografado (age/GPG)");
        writer.WriteLine("  dotnet Parabellum.Host.dll config show     Exibe configurações ativas (sem segredos)");
        writer.WriteLine("  dotnet Parabellum.Host.dll config validate Valida variáveis obrigatórias para produção");
    }
}
