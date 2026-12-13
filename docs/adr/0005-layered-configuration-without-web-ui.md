# ADR 0005: Layered Configuration Management Without a Web UI

- **Status:** Accepted
- **Date:** 2026-12-12

## Context

Parabellum intentionally ships without an administrative web application in v1 to avoid building, hosting, and securing a public-facing financial admin panel. However, different kinds of configuration change at different frequencies and have different security postures.

## Decision

Configuration is partitioned strictly by responsibility, with **no setting duplicated across multiple stores**:

1. **Secrets (`.env` / Environment Variables only):**
   - Pluggy `ClientId`/`ClientSecret`, Supabase connection strings and `sb_secret_...`, Notion integration token, Telegram bot token, and optional webhook signing secret.
   - Validated at startup via typed `.NET Options` (`ValidateOnStart`). Never readable or editable from Telegram, Notion, or Git.
2. **Infrastructure Wiring (`appsettings.json` + Environment Variables):**
   - `Pluggy:ItemIds`, Notion data source IDs, `Telegram:AllowedChatId`, timezone (`America/Sao_Paulo`), sync cron schedule, and OTLP endpoint.
3. **Categorization & Merchant Normalization Rules (`config/rules.yaml` in Git):**
   - Authored in YAML (`YamlDotNet`) so inline comments and clean Git diffs are supported.
   - Validated on load; if a reload encounters invalid YAML or invalid regexes, the worker logs an error, alerts on Telegram, and retains the last valid in-memory rule snapshot.
   - Retroactive re-application requires explicit preview/confirmation (`rules apply --dry-run` followed by `rules apply`).
4. **Domain Preferences (Notion Configuration Data Sources):**
   - Category definitions, monthly budgets, and custom account/card nicknames live in Notion and are pulled incrementally during sync.
5. **Operational Knobs (`settings` table in Supabase + `config_changes` audit log):**
   - Runtime toggles (`daily_summary_time`, `alerts_enabled`, `silence_empty_daily_summary`, `high_daily_spend_multiplier`) are typed, validated, and adjustable via Telegram `/config` or CLI, with every mutation recorded in `config_changes` (never storing secrets).

## Consequences

- **Positive:** Zero web attack surface; secrets never leave environment variables; business rules stay version-controlled with dry-run impact analysis; day-to-day tweaks work from Telegram and Notion.
- **Negative:** Changing `itemId`s or rotating tokens requires updating `.env` and restarting the Docker container. If a web admin UI is ever needed in the future, a dedicated ADR will require single-user Supabase Auth + MFA behind Tailscale/private networking.
