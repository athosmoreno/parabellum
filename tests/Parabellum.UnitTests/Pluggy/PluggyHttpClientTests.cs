using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;
using Parabellum.Infrastructure.Pluggy;
using Xunit;

namespace Parabellum.UnitTests.Pluggy;

public sealed class PluggyHttpClientTests
{
    [Fact]
    public async Task Client_CachesAuthTokenAcrossRequests_FollowsV2CursorPagination_AndSanitizesPii()
    {
        var authCalls = 0;
        var seenApiKeys = new List<string>();

        Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder = (request, _) =>
        {
            var pathAndQuery = request.RequestUri!.PathAndQuery;

            if (request.Method == HttpMethod.Post && pathAndQuery == "/auth")
            {
                Interlocked.Increment(ref authCalls);
                return JsonFixtureResponse("auth_response.json");
            }

            if (request.Headers.TryGetValues(PluggyAuthHandler.ApiKeyHeaderName, out var values))
            {
                seenApiKeys.Add(values.Single());
            }

            return pathAndQuery switch
            {
                "/items/a0922d6f-2007-4169-a181-b961500608db" => JsonFixtureResponse("item_meu_pluggy.json"),
                "/accounts?itemId=a0922d6f-2007-4169-a181-b961500608db&page=1&pageSize=100" => JsonFixtureResponse("accounts_page1.json"),
                "/bills?accountId=acc-card-001&page=1&pageSize=100" => JsonFixtureResponse("bills_page1.json"),
                "/v2/transactions?accountId=acc-checking-001&pageSize=500" => JsonFixtureResponse("transactions_checking_page1.json"),
                "/v2/transactions?accountId=acc-checking-001&after=cursor_page_2_opaque" => JsonFixtureResponse("transactions_checking_page2.json"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        };

        using var provider = BuildPluggyTestContainer(responder);
        var client = provider.GetRequiredService<PluggyHttpClient>();

        var item = await client.GetItemAsync("a0922d6f-2007-4169-a181-b961500608db");
        var accounts = await client.GetAccountsAsync(item.Id);
        var bills = await client.GetBillsAsync("acc-card-001");
        var checkingTransactions = await client.GetTransactionsAsync("acc-checking-001", fromDate: null);

        Assert.Equal(1, authCalls);
        Assert.All(seenApiKeys, key => Assert.Equal("pluggy_temp_test_key_9f8e7d6c5b4a", key));

        Assert.Equal("Nubank (MeuPluggy)", item.ConnectorName);
        Assert.Equal("UPDATED", item.Status);
        Assert.NotNull(item.ConsentExpiresAt);

        Assert.Equal(2, accounts.Count);
        var card = Assert.Single(accounts, x => x.Id == "acc-card-001");
        Assert.Equal("8670", card.LastFourDigits);
        Assert.Equal(20000.00m, card.CreditData?.CreditLimit);
        Assert.Equal(new DateOnly(2026, 12, 18), card.CreditData?.BalanceCloseDate);

        Assert.Equal(2, bills.Count);
        Assert.Equal(3, checkingTransactions.Count);
        Assert.Equal("Supermercado Central", checkingTransactions[2].MerchantName);
    }

    [Fact]
    public async Task Client_RefreshesApiKeyAutomatically_WhenRequestReceives401Unauthorized()
    {
        var authCalls = 0;
        var itemCalls = 0;

        Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder = (request, _) =>
        {
            var path = request.RequestUri!.PathAndQuery;
            if (request.Method == HttpMethod.Post && path == "/auth")
            {
                var callNum = Interlocked.Increment(ref authCalls);
                var json = $$"""{"apiKey":"token_generation_{{callNum}}"}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            if (path == "/items/a0922d6f-2007-4169-a181-b961500608db")
            {
                var attempt = Interlocked.Increment(ref itemCalls);
                var key = request.Headers.GetValues(PluggyAuthHandler.ApiKeyHeaderName).Single();
                if (attempt == 1 && key == "token_generation_1")
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                Assert.Equal("token_generation_2", key);
                return JsonFixtureResponse("item_meu_pluggy.json");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        using var provider = BuildPluggyTestContainer(responder);
        var client = provider.GetRequiredService<PluggyHttpClient>();

        var item = await client.GetItemAsync("a0922d6f-2007-4169-a181-b961500608db");

        Assert.Equal("a0922d6f-2007-4169-a181-b961500608db", item.Id);
        Assert.Equal(2, authCalls);
        Assert.Equal(2, itemCalls);
    }

    [Fact]
    public async Task Client_ReportsWarnings_OnRepeatedCursor_NullAmount_AndTruncatesLongStrings()
    {
        var longDescription = new string('A', 700);
        Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder = (request, _) =>
        {
            var path = request.RequestUri!.PathAndQuery;
            if (request.Method == HttpMethod.Post && path == "/auth")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"apiKey":"k1"}""", Encoding.UTF8, "application/json")
                };
            }

            if (path.StartsWith("/v2/transactions", StringComparison.Ordinal))
            {
                var body = $$"""
                {
                  "results": [
                    {
                      "id": "tx-missing-amount",
                      "accountId": "acc-1",
                      "date": "2026-12-10",
                      "description": "NO AMOUNT",
                      "currencyCode": "BRL",
                      "type": "DEBIT",
                      "status": "POSTED"
                    },
                    {
                      "id": "tx-fx-converted",
                      "accountId": "acc-1",
                      "date": "2026-12-11",
                      "description": "{{longDescription}}",
                      "amount": 10.00,
                      "amountInAccountCurrency": 55.20,
                      "currencyCode": "USD",
                      "type": "DEBIT",
                      "status": "POSTED"
                    }
                  ],
                  "next": "?accountId=acc-1&pageSize=500"
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }

            if (path.StartsWith("/accounts", StringComparison.Ordinal))
            {
                const string accountsJson = """
                {
                  "page": 1,
                  "totalPages": 1,
                  "results": [
                    { "id": "acc-null-bal", "itemId": "i1", "type": "BANK", "name": "Conta", "balance": null, "currencyCode": "BRL" }
                  ]
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(accountsJson, Encoding.UTF8, "application/json")
                };
            }

            if (path.StartsWith("/bills", StringComparison.Ordinal))
            {
                const string billsJson = """
                {
                  "page": 1,
                  "totalPages": 1,
                  "results": [
                    { "id": "bill-null-total", "dueDate": "2026-12-20", "totalAmount": null, "totalAmountCurrencyCode": "BRL" }
                  ]
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(billsJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        using var provider = BuildPluggyTestContainer(responder);
        var client = provider.GetRequiredService<PluggyHttpClient>();

        var txResult = await client.GetTransactionsWithWarningsAsync("acc-1", fromDate: null);
        Assert.Single(txResult.Items);
        Assert.Equal(512, txResult.Items[0].Description.Length);
        Assert.Equal("BRL", txResult.Items[0].CurrencyCode);
        Assert.Equal(55.20m, txResult.Items[0].Amount);
        Assert.Contains(txResult.Warnings, w => w.Contains("missing amount", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(txResult.Warnings, w => w.Contains("Repeated cursor", StringComparison.OrdinalIgnoreCase));

        var accounts = await client.GetAccountsAsync("i1");
        Assert.Null(Assert.Single(accounts).Balance);

        var bills = await client.GetBillsAsync("acc-1");
        Assert.Null(Assert.Single(bills).TotalAmount);
    }

    private static ServiceProvider BuildPluggyTestContainer(
        Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder)
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IOptions<PluggyOptions>>(Options.Create(new PluggyOptions
        {
            BaseUrl = "https://api.pluggy.ai",
            ClientId = "test-client-id",
            ClientSecret = "test-client-secret",
            ItemIds = ["a0922d6f-2007-4169-a181-b961500608db"]
        }));

        services.AddHttpClient(PluggyAuthTokenProvider.AuthHttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://api.pluggy.ai/");
        }).ConfigurePrimaryHttpMessageHandler(() => new RoutingHttpMessageHandler(responder));

        services.AddSingleton<PluggyAuthTokenProvider>();
        services.AddTransient<PluggyAuthHandler>();

        services.AddHttpClient<PluggyHttpClient>(client =>
        {
            client.BaseAddress = new Uri("https://api.pluggy.ai/");
        })
        .AddHttpMessageHandler<PluggyAuthHandler>()
        .ConfigurePrimaryHttpMessageHandler(() => new RoutingHttpMessageHandler(responder));

        return services.BuildServiceProvider();
    }

    private static HttpResponseMessage JsonFixtureResponse(string fixtureFileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Pluggy", fixtureFileName);
        var content = File.ReadAllText(path, Encoding.UTF8);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }

    private sealed class RoutingHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(responder(request, cancellationToken));
    }
}
