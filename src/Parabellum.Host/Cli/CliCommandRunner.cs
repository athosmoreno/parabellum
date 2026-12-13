using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
                "notion" or "telegram" or "report" or "rules" or "backup" => HandleUpcomingPhaseStub(primary, args[1..], stdout),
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

    private int HandleConfig(string[] subArgs, TextWriter stdout, TextWriter stderr)
    {
        var action = subArgs.Length > 0 ? subArgs[0].Trim().ToLowerInvariant() : "show";
        var pluggy = services.GetRequiredService<IOptions<PluggyOptions>>().Value;
        var db = services.GetRequiredService<IOptions<DatabaseOptions>>().Value;
        var telemetry = services.GetRequiredService<IOptions<TelemetryOptions>>().Value;
        var items = pluggy.GetDistinctItemIds();

        switch (action)
        {
            case "show":
                stdout.WriteLine("=== Configuração Ativa (segredos mascarados) ===");
                stdout.WriteLine($"Fuso horário:               {telemetry.TimeZoneId}");
                stdout.WriteLine($"Pluggy BaseUrl:             {pluggy.BaseUrl}");
                stdout.WriteLine($"Pluggy Credenciais:         {(!string.IsNullOrWhiteSpace(pluggy.ClientId) && !string.IsNullOrWhiteSpace(pluggy.ClientSecret) ? "configuradas" : "AUSENTES")}");
                stdout.WriteLine($"Pluggy ItemIds ({items.Count}/{PluggyOptions.MeuPluggyMaxConnections}):       {(items.Count == 0 ? "nenhum" : string.Join(", ", items.Select(SensitiveDataRedactor.MaskIdentifier)))}");
                stdout.WriteLine($"Pluggy Cron Agendado:       {pluggy.SyncCron} (ativo={pluggy.EnableScheduledSync})");
                stdout.WriteLine($"Janela incremental:         {pluggy.IncrementalLookbackDays} dias");
                stdout.WriteLine($"Retenção de sync_runs:      {db.SyncRunRetentionDays} dias");
                stdout.WriteLine($"AutoMigrateOnStartup:       {db.AutoMigrateOnStartup}");
                stdout.WriteLine($"OTLP Endpoint:              {(string.IsNullOrWhiteSpace(telemetry.OtlpEndpoint) ? "desativado (apenas JSON stdout)" : telemetry.OtlpEndpoint)}");
                return CliExitCodes.Success;

            case "validate":
                if (string.IsNullOrWhiteSpace(db.ConnectionString))
                {
                    stderr.WriteLine("Configuração inválida: Database__ConnectionString não informada.");
                    return CliExitCodes.InvalidArgumentsOrConfiguration;
                }

                if (string.IsNullOrWhiteSpace(pluggy.ClientId) || string.IsNullOrWhiteSpace(pluggy.ClientSecret))
                {
                    stderr.WriteLine("Configuração inválida: Pluggy__ClientId e Pluggy__ClientSecret são obrigatórios.");
                    return CliExitCodes.InvalidArgumentsOrConfiguration;
                }

                if (items.Count is 0 or > PluggyOptions.MeuPluggyMaxConnections)
                {
                    stderr.WriteLine($"Configuração inválida: informe entre 1 e {PluggyOptions.MeuPluggyMaxConnections} itemIds do Meu Pluggy.");
                    return CliExitCodes.InvalidArgumentsOrConfiguration;
                }

                stdout.WriteLine("Configuração validada com sucesso.");
                return CliExitCodes.Success;

            default:
                stderr.WriteLine("Uso esperado: config show | config validate");
                return CliExitCodes.InvalidArgumentsOrConfiguration;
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
        writer.WriteLine("  dotnet Parabellum.Host.dll config show     Exibe configurações ativas (sem segredos)");
        writer.WriteLine("  dotnet Parabellum.Host.dll config validate Valida variáveis obrigatórias para produção");
    }
}
