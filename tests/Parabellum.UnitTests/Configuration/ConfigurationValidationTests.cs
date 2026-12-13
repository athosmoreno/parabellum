using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;
using Parabellum.Infrastructure;
using Parabellum.Infrastructure.Configuration;
using Xunit;

namespace Parabellum.UnitTests.Configuration;

public sealed class ConfigurationValidationTests
{
    [Fact]
    public void DatabaseValidator_FailsWhenConnectionStringMissing_AndPassesWhenPresent()
    {
        var validator = new DatabaseOptionsValidator();

        var invalid = validator.Validate(null, new DatabaseOptions { ConnectionString = "" });
        Assert.True(invalid.Failed);

        var valid = validator.Validate(null, new DatabaseOptions { ConnectionString = "Host=localhost;Database=parabellum;SSL Mode=Require" });
        Assert.True(valid.Succeeded);
    }

    [Fact]
    public void PluggyValidator_FailsOnMissingCredentials_OrInvalidCron()
    {
        var validator = new PluggyOptionsValidator(new StubHostEnvironment(Environments.Production));

        var missingClient = validator.Validate(null, new PluggyOptions
        {
            BaseUrl = "https://api.pluggy.ai",
            ClientId = "",
            ClientSecret = "secret",
            ItemIds = ["item-1"],
            SyncCron = "0 */6 * * *"
        });
        Assert.True(missingClient.Failed);

        var badCron = validator.Validate(null, new PluggyOptions
        {
            BaseUrl = "https://api.pluggy.ai",
            ClientId = "id",
            ClientSecret = "secret",
            ItemIds = ["item-1"],
            SyncCron = "not-a-cron"
        });
        Assert.True(badCron.Failed);

        var ok = validator.Validate(null, new PluggyOptions
        {
            BaseUrl = "https://api.pluggy.ai",
            ClientId = "id",
            ClientSecret = "secret",
            ItemIds = ["item-1"],
            SyncCron = "0 */6 * * *"
        });
        Assert.True(ok.Succeeded);
    }

    [Theory]
    [InlineData("https://api.pluggy.ai", "Production", true)]
    [InlineData("http://api.pluggy.ai", "Production", false)]
    [InlineData("http://localhost:8080", "Production", false)]
    [InlineData("http://localhost:8080", "Development", true)]
    [InlineData("http://127.0.0.1:8080", "Staging", true)]
    [InlineData("ftp://api.pluggy.ai", "Development", false)]
    [InlineData("not-a-url", "Development", false)]
    public void PluggyValidator_EnforcesHttps_AllowingHttpLocalhostOnlyInNonProduction(
        string baseUrl,
        string environmentName,
        bool expectedValid)
    {
        var validator = new PluggyOptionsValidator(new StubHostEnvironment(environmentName));
        var result = validator.Validate(null, new PluggyOptions
        {
            BaseUrl = baseUrl,
            ClientId = "id",
            ClientSecret = "secret",
            ItemIds = ["item-1"],
            SyncCron = "0 */6 * * *"
        });

        Assert.Equal(expectedValid, result.Succeeded);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("https://otlp.example.com:4318", true)]
    [InlineData("http://openobserve:5080/api/default", true)]
    [InlineData("http://localhost:4318", true)]
    [InlineData("http://10.0.0.5:4318", true)]
    [InlineData("http://172.18.0.3:4318", true)]
    [InlineData("http://192.168.1.50:4318", true)]
    [InlineData("http://collector.internal:4318", true)]
    [InlineData("http://otlp.example.com:4318", false)]
    [InlineData("http://8.8.8.8:4318", false)]
    [InlineData("invalid-endpoint", false)]
    public void TelemetryValidator_ValidatesOtlpEndpointSchemeAndInternalHosts(
        string? endpoint,
        bool expectedValid)
    {
        var validator = new TelemetryOptionsValidator();
        var result = validator.Validate(null, new TelemetryOptions
        {
            ServiceName = "parabellum-worker",
            TimeZoneId = "America/Sao_Paulo",
            OtlpEndpoint = endpoint
        });

        Assert.Equal(expectedValid, result.Succeeded);
    }

    [Fact]
    public async Task HostStartup_FailsFastWithOptionsValidationException_WhenConfigInvalid()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Production
        });

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = "",
            ["Pluggy:BaseUrl"] = "http://api.pluggy.ai",
            ["Pluggy:ClientId"] = "",
            ["Pluggy:ClientSecret"] = "",
            ["Pluggy:SyncCron"] = "invalid cron",
            ["Telemetry:OtlpEndpoint"] = "http://public-collector.example.com:4318"
        });

        builder.Services.AddParabellumInfrastructure(builder.Configuration, registerBackgroundWorkers: false);

        using var host = builder.Build();
        var ex = await Assert.ThrowsAsync<AggregateException>(() => host.StartAsync());
        Assert.Contains(ex.InnerExceptions, inner => inner is OptionsValidationException);
    }

    [Fact]
    public async Task HostStartup_ThrowsOptionsValidationException_WhenSingleOptionFails()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Production
        });

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = "Host=localhost;Database=parabellum;SSL Mode=Require",
            ["Pluggy:BaseUrl"] = "https://api.pluggy.ai",
            ["Pluggy:ClientId"] = "id",
            ["Pluggy:ClientSecret"] = "secret",
            ["Pluggy:ItemIdsCsv"] = "item-1",
            ["Pluggy:SyncCron"] = "bad-cron"
        });

        builder.Services.AddParabellumInfrastructure(builder.Configuration, registerBackgroundWorkers: false);

        using var host = builder.Build();
        await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Parabellum.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
