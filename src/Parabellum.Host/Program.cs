using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;
using Parabellum.Host.Cli;
using Parabellum.Infrastructure;
using Parabellum.Infrastructure.Telemetry;

var isCliInvocation = args.Length > 0;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = isCliInvocation ? [] : args,
    ContentRootPath = AppContext.BaseDirectory
});

builder.AddParabellumTelemetry();
builder.Services.AddParabellumInfrastructure(
    builder.Configuration,
    registerBackgroundWorkers: !isCliInvocation);
builder.Services.AddTransient<CliCommandRunner>();

using var host = builder.Build();

if (isCliInvocation)
{
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };

    var runner = host.Services.GetRequiredService<CliCommandRunner>();
    return await runner.ExecuteAsync(args, Console.Out, Console.Error, cts.Token).ConfigureAwait(false);
}

var dbOptions = host.Services.GetRequiredService<IOptions<DatabaseOptions>>().Value;
_ = host.Services.GetRequiredService<IOptions<PluggyOptions>>().Value;
_ = host.Services.GetRequiredService<IOptions<TelemetryOptions>>().Value;
if (dbOptions.AutoMigrateOnStartup)
{
    await using var scope = host.Services.CreateAsyncScope();
    var migrator = scope.ServiceProvider.GetRequiredService<IDatabaseMigrationRunner>();
    await migrator.MigrateAsync().ConfigureAwait(false);
}

await host.RunAsync().ConfigureAwait(false);
return CliExitCodes.Success;
