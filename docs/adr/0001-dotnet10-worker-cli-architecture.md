# ADR 0001: Single-Process .NET 10 LTS Worker Service with Embedded Admin CLI

- **Status:** Accepted
- **Date:** 2026-12-12

## Context

Parabellum is a single-user, self-hosted personal finance manager that synchronizes financial accounts, transactions, and credit card bills from Pluggy (via the personal-use Meu Pluggy path) into Supabase Postgres, projects data into Notion databases/data sources, and serves fast queries and a 21:00 daily summary over a private Telegram bot.

Key operational constraints:
1. No web dashboard or administrative web UI is desired in v1.
2. The service runs outside the user's laptop in a Docker container (targeting x86_64 and ARM64 hosts such as Oracle Cloud Always Free or small Linux VPS instances).
3. Administrative tasks (`sync`, `sync --full`, `status`, `notion setup`, `telegram test`, `report daily`, `config`, `rules apply`, `backup`) must be executable directly inside the container without deploying separate binaries.
4. Scheduled jobs (periodic sync and 21:00 daily summary) must strictly honor the `America/Sao_Paulo` timezone.

We also evaluated running the entire workload on Supabase Edge Functions (Deno/TypeScript) triggered by `pg_cron`.

## Decision

1. **Runtime:** Target **.NET 10 LTS** (`net10.0`, supported through November 2028) using `Microsoft.Extensions.Hosting`.
2. **Dual-Mode Single Executable (`Parabellum.Host`):**
   - Invoked with **no arguments**, `Parabellum.Host` starts the long-running `IHost` running `BackgroundService` loops (`PluggySyncBackgroundService` with startup catch-up, `WorkerHeartbeatService`, and in future phases Telegram long-polling bot, daily summary scheduler, and alert monitor).
   - Invoked **with CLI arguments**, `Parabellum.Host` executes the zero-dependency `CliCommandRunner` subcommand dispatcher against the exact same DI container, fail-fast configuration validation, and logging/telemetry pipeline, then exits with explicit POSIX exit codes (`0` success, `1` runtime failure, `2` invalid configuration/arguments, `3` PostgreSQL/process lock contended, `4` partial synchronization).
3. **In-Process Timezone-Aware Scheduling & Startup Catch-Up:**
   - Use `Cronos` evaluated explicitly against `BrazilTime.ResolveTimeZone` (`America/Sao_Paulo`) with `TimeProvider`-backed delays (`Task.Delay(..., timeProvider, ...)`), `PeriodicTimer` for container health heartbeats, and startup catch-up checks when the last `succeeded` `sync_runs` entry exceeds `Pluggy:StartupCatchUpThresholdHours` (default `12h`), rather than Quartz.NET or `pg_cron` + Edge Functions.
   - Execution durability, cross-process coordination (`pg_try_advisory_lock`), and deduplication are persisted in PostgreSQL (`sync_runs` and `daily_summaries`) rather than 11 framework-specific Quartz tables.
4. **No Open Inbound Ports by Default:**
   - Outbound long polling is used for Telegram and scheduled polling is used for Meu Pluggy (which refreshes once every 24 hours on Pluggy's side). No inbound HTTP listener is bound unless an optional health or webhook endpoint is explicitly enabled.

## Consequences

- **Positive:** Single multi-arch container image, minimal RAM footprint (~60-100 MB RSS idle), deterministic `America/Sao_Paulo` scheduling without Edge Function CPU/wall-clock timeout constraints during rate-limited Notion backfills (3 req/s).
- **Negative / Mitigations:** If the VM goes down, scheduled runs stop; mitigated via idempotent catch-up checks on startup and an optional dead-man's switch heartbeat ping (e.g., `healthchecks.io`).
