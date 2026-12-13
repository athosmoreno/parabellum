using System.Net;

namespace Parabellum.Infrastructure.Pluggy;

public sealed class PluggyAuthHandler(PluggyAuthTokenProvider tokenProvider) : DelegatingHandler
{
    public const string ApiKeyHeaderName = "X-API-KEY";

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var apiKey = await tokenProvider.GetApiKeyAsync(cancellationToken).ConfigureAwait(false);
        SetApiKeyHeader(request, apiKey);

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized || request.Content is not null)
        {
            return response;
        }

        response.Dispose();

        var refreshedKey = await tokenProvider
            .RefreshAfterUnauthorizedAsync(apiKey, cancellationToken)
            .ConfigureAwait(false);

        using var retryRequest = CloneBodylessRequest(request);
        SetApiKeyHeader(retryRequest, refreshedKey);
        return await base.SendAsync(retryRequest, cancellationToken).ConfigureAwait(false);
    }

    private static void SetApiKeyHeader(HttpRequestMessage request, string apiKey)
    {
        request.Headers.Remove(ApiKeyHeaderName);
        request.Headers.TryAddWithoutValidation(ApiKeyHeaderName, apiKey);
    }

    private static HttpRequestMessage CloneBodylessRequest(HttpRequestMessage original)
    {
        var clone = new HttpRequestMessage(original.Method, original.RequestUri)
        {
            Version = original.Version,
            VersionPolicy = original.VersionPolicy
        };

        foreach (var header in original.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return clone;
    }
}
