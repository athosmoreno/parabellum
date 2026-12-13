using System.Diagnostics;
using Xunit;

namespace Parabellum.IntegrationTests.Persistence;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class PostgresFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> DockerAvailable = new(CheckDockerAvailability);

    public PostgresFactAttribute()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PARABELLUM_TEST_POSTGRES_CONNECTION_STRING")))
        {
            return;
        }

        if (IsRequiredEnvironment())
        {
            return;
        }

        if (!DockerAvailable.Value)
        {
            Skip = "Docker daemon is not running locally and PARABELLUM_TEST_POSTGRES_CONNECTION_STRING is not set.";
        }
    }

    private static bool IsRequiredEnvironment()
        => string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(Environment.GetEnvironmentVariable("PARABELLUM_REQUIRE_POSTGRES_TESTS"), "true", StringComparison.OrdinalIgnoreCase);

    private static bool CheckDockerAvailability()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "docker",
                Arguments = "info --format {{.ServerVersion}}",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });

            if (process is null)
            {
                return false;
            }

            if (!process.WaitForExit(3000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
