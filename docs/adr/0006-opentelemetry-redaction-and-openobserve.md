# ADR 0006: OpenTelemetry Instrumentation, PII Redaction, and Optional OpenObserve Backend

- **Status:** Accepted
- **Date:** 2026-12-12

## Context

Even for a single-user personal finance system, diagnosing API latency, rate limiting, or failed sync runs requires structured logs, metrics, and distributed traces correlated by `trace_id`, `span_id`, and `sync_run_id`. At the same time:
- Financial privacy is paramount: secrets, API keys, CPFs/CNPJs, full account/card numbers, raw transaction descriptions, and individual transaction amounts must never leak into `Information`-level logs.
- The observability backend must be 100% open source, lightweight enough for a modest VM, and never exposed to the public internet.

## Decision

1. **Vendor-Neutral OpenTelemetry Instrumentation:**
   - Configure `OpenTelemetry.Extensions.Hosting` from Phase 1 for **Traces** (`ActivitySource("Parabellum")`, `HttpClient` with sanitized URL templates, and `Npgsql` via `.AddSource("Npgsql")` with SQL parameter values kept off by default), **Metrics** (`Meter("Parabellum")`, sync duration, processed counts, integration errors, last sync age, Supabase DB size), and **Logs** (`RedactingOpenTelemetryLogProcessor`).
2. **Always-On Masked JSON Console Output + Optional OTLP Export:**
   - Structured JSON logs (including `trace_id`, `span_id`, and `sync_run_id` scopes) are always written to container `stdout` with Docker log rotation so `docker compose logs` works even when no telemetry collector is running.
   - When `Telemetry:OtlpEndpoint` is configured (HTTPS required unless targeting a local/internal host), logs, metrics, and traces are exported via OTLP.
3. **Centralized Redaction Utility (`SensitiveDataRedactor`):**
   - Applied across log messages, exception details, and custom telemetry attributes to scrub bearer tokens, `X-API-KEY`, `sb_secret_*`, connection string passwords, CPF/CNPJ patterns, and digit sequences longer than 6 digits.
4. **OpenObserve via Docker Compose Profile (`observability`):**
   - Include **OpenObserve** (AGPL-3.0, single Rust binary) in `docker-compose.yml` under `profiles: ["observability"]`, pinned to an immutable release tag and manifest digest (`v1.2.0@sha256:...`), bound strictly to `127.0.0.1:5080`, requiring explicit `OPENOBSERVE_ROOT_PASSWORD` (no insecure default), with `read_only: true`, `cap_drop: [ALL]`, and 30-day retention (`ZO_COMPACT_DATA_RETENTION_DAYS=30`).

## Consequences

- **Positive:** Runs with near-zero extra RAM on 1 GB hosts when the `observability` profile is off, while unlocking full SQL-searchable logs, metrics, and trace waterfalls on 2-4+ GB hosts with a single flag (`docker compose --profile observability up -d`).
- **Negative:** Care must be taken by contributors to pass untrusted strings through `SensitiveDataRedactor` and keep individual amounts out of `Information` log templates (enforced via unit tests).
