# ADR 0003: Custom Thin Typed HTTP Clients for Pluggy and Notion, and Telegram.Bot v22

- **Status:** Accepted
- **Date:** 2026-12-12

## Context

Parabellum integrates with three external HTTP APIs:
1. **Pluggy API (`https://api.pluggy.ai`)** under the **Meu Pluggy** personal-use path:
   - `POST /auth` returns a temporary `apiKey` (valid for 2 hours) passed in `X-API-KEY`.
   - `GET /v2/items` is unavailable for Meu Pluggy accounts; configured `itemId`s must be fetched individually via `GET /items/{id}`.
   - `GET /accounts?itemId={id}` and `GET /bills?accountId={id}` use page-based pagination (`page`, `totalPages`, `results`).
   - `GET /v2/transactions?accountId={id}` uses opaque cursor-based pagination (`results`, `next`).
2. **Notion API (`https://api.notion.com/v1`)**:
   - Starting in `Notion-Version: 2025-09-03`, Notion split **Databases** (containers) from **Data Sources** (tables holding schema and pages). Creating pages requires `parent.data_source_id`, creating databases nests columns inside `initial_data_source.properties`, and querying records targets `POST /v1/data_sources/{data_source_id}/query`.
   - Enforces ~3 requests/second (180 req/min) per integration and returns `429 Too Many Requests` with a `Retry-After` header.
3. **Telegram Bot API**:
   - Mature official-style .NET client exists in `Telegram.Bot` v22.x targeting .NET 8/9/10.

We evaluated community SDKs for Pluggy and `Notion.Net` for Notion.

## Decision

1. **Pluggy:** Build a thin typed `HttpClient` (`PluggyHttpClient`) registered via `IHttpClientFactory` using `System.Text.Json`:
   - `PluggyAuthHandler` caches the `X-API-KEY` in memory for 110 minutes (out of its 2-hour TTL) and performs single-flight (`SemaphoreSlim`) token refresh on `401 Unauthorized`.
   - Resilient retry + circuit breaker via `Microsoft.Extensions.Http.Resilience` honoring `Retry-After`.
   - Sensitive fields returned by banks (such as `taxNumber` and `owner` on accounts) are omitted from DTOs at the serialization boundary; account `number` is stripped to at most the trailing 4 digits. Unknown/undocumented optional fields degrade gracefully without throwing.
2. **Notion:** Build a thin typed `HttpClient` (`NotionHttpClient`) targeting `Notion-Version: 2025-09-03` instead of adopting `Notion.Net`:
   - Avoids `Newtonsoft.Json` dependency and opaque internal HTTP wrappers.
   - Integrates directly with `System.Threading.RateLimiting.TokenBucketRateLimiter` (3 req/s proactive throttling), explicit `429 Retry-After` pause/retry handling, OpenTelemetry HTTP spans, and deterministic `HttpMessageHandler` unit tests.
3. **Telegram:** Use **`Telegram.Bot` (v22.x)** over outbound long polling with a strict `chat_id` allowlist guard at the update entry point.

## Consequences

- **Positive:** Full compliance with Meu Pluggy constraints and Notion's `data_sources` model; zero fragile third-party SDK transitive dependencies for financial APIs; 100% offline testability via fake `HttpMessageHandler` fixtures.
- **Negative:** Requires maintaining ~300-400 lines of DTOs per custom HTTP client, which matches the small, stable surface area we actually consume.
