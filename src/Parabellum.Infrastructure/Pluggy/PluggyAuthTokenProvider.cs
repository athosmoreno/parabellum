using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;

namespace Parabellum.Infrastructure.Pluggy;

public sealed class PluggyAuthTokenProvider(
    IHttpClientFactory httpClientFactory,
    IOptions<PluggyOptions> options,
    TimeProvider timeProvider,
    ILogger<PluggyAuthTokenProvider> logger) : IDisposable
{
    public const string AuthHttpClientName = "PluggyAuth";
    private static readonly TimeSpan CachedKeyLifetime = TimeSpan.FromMinutes(110);

    private readonly SemaphoreSlim _mutex = new(1, 1);
    private string? _cachedApiKey;
    private DateTimeOffset _expiresAtUtc = DateTimeOffset.MinValue;

    public async Task<string> GetApiKeyAsync(CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        if (!string.IsNullOrEmpty(_cachedApiKey) && now < _expiresAtUtc)
        {
            return _cachedApiKey;
        }

        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = timeProvider.GetUtcNow();
            if (!string.IsNullOrEmpty(_cachedApiKey) && now < _expiresAtUtc)
            {
                return _cachedApiKey;
            }

            return await FetchNewApiKeyLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<string> RefreshAfterUnauthorizedAsync(string rejectedApiKey, CancellationToken cancellationToken = default)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // If another concurrent caller already rotated the key, reuse the rotated key.
            if (!string.IsNullOrEmpty(_cachedApiKey) &&
                !string.Equals(_cachedApiKey, rejectedApiKey, StringComparison.Ordinal) &&
                timeProvider.GetUtcNow() < _expiresAtUtc)
            {
                return _cachedApiKey;
            }

            logger.LogInformation("Pluggy API key expired or rejected with 401; requesting a new temporary key.");
            return await FetchNewApiKeyLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _mutex.Release();
        }
    }

    private async Task<string> FetchNewApiKeyLockedAsync(CancellationToken cancellationToken)
    {
        var pluggyOptions = options.Value;
        if (string.IsNullOrWhiteSpace(pluggyOptions.ClientId) || string.IsNullOrWhiteSpace(pluggyOptions.ClientSecret))
        {
            throw new InvalidOperationException("Pluggy ClientId and ClientSecret must be configured.");
        }

        using var client = httpClientFactory.CreateClient(AuthHttpClientName);
        using var response = await client.PostAsJsonAsync(
            "auth",
            new AuthRequest(pluggyOptions.ClientId, pluggyOptions.ClientSecret),
            cancellationToken).ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        var payload = await response.Content.ReadFromJsonAsync<AuthResponse>(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(payload?.ApiKey))
        {
            throw new InvalidOperationException("Pluggy /auth returned an empty apiKey.");
        }

        _cachedApiKey = payload.ApiKey;
        _expiresAtUtc = timeProvider.GetUtcNow().Add(CachedKeyLifetime);
        logger.LogDebug("Obtained new Pluggy temporary API key valid until {ExpiresAtUtc:O}.", _expiresAtUtc);
        return _cachedApiKey;
    }

    public void Dispose() => _mutex.Dispose();

    private sealed record AuthRequest(
        [property: JsonPropertyName("clientId")] string ClientId,
        [property: JsonPropertyName("clientSecret")] string ClientSecret);

    private sealed record AuthResponse(
        [property: JsonPropertyName("apiKey")] string? ApiKey);
}
