# ADR 0002: Supabase Postgres (`sa-east-1`), Standard SQL Schema, Low-Egress Views, and Deny-All RLS

- **Status:** Accepted
- **Date:** 2026-12-12

## Context

Supabase Managed Postgres (`sa-east-1`, São Paulo) serves as the single source of truth, while Notion acts strictly as a synchronized read/edit projection. The deployment targets the **Supabase Free Plan**, whose confirmed operational limits are:
- **500 MB** database storage per project
- **5 GB** total egress per organization
- **1 GB** private Storage
- No automated managed database backups
- Automatic project pause after **7 days of inactivity**
- Modern API keys: `sb_publishable_...` (replaces `anon`) and `sb_secret_...` (replaces `service_role`)

Because there is no public or browser client, no data should ever be readable or writable through Supabase's public Data APIs (PostgREST / GraphQL / Realtime) using `sb_publishable_...`. At the same time, the database schema must avoid proprietary Supabase extensions in business tables so migrating to vanilla self-hosted Postgres remains trivial.

## Decision

1. **Standard Postgres Schema via EF Core 10 + Npgsql:**
   - All domain tables live in `public` using standard PostgreSQL types (`uuid`, `varchar`, `text`, `numeric(18,2)`, `date`, `timestamptz`, `jsonb`) and `snake_case` naming enforced by `SnakeCaseNamingExtensions`.
   - All timestamps are persisted in UTC (`timestamptz`), while business dates (`business_date`, `closing_date`, `due_date`, `reference_date`) use `date` computed in `America/Sao_Paulo`.
2. **Dual Connection Strings (Least-Privilege Runtime vs. Owner Direct):**
   - Runtime operations use `Database:ConnectionString` (or `ConnectionStrings:Database` fallback) pointing to the Supavisor connection pooler (Session mode port `5432`) as the dedicated least-privilege role `parabellum_worker` (DML-only, `NOBYPASSRLS`, no DDL or `__ef_migrations_history` privileges).
   - Schema migrations (`db migrate`) and encrypted logical backups (`backup`) use `Database:DirectConnectionString` as the schema owner (`postgres`), falling back to `Database:ConnectionString` when omitted, with `Database:AutoMigrateOnStartup=false` in production.
3. **Storage, Egress & Off-Site Backup Discipline:**
   - Do **not** store full raw Pluggy JSON responses or application logs in Postgres.
   - Rotate `sync_runs` rows older than 90 days automatically.
   - Create SQL views (`v_monthly_cashflow_summary`, `v_monthly_category_spending`, `v_card_current_cycle`, `v_upcoming_bills`) with `WITH (security_invoker = true, security_barrier = true)` and `fn_db_storage_stats()` so bot queries and health checks transfer tiny aggregated rows and always honor caller permissions/RLS.
   - Provide `backup` CLI to export compressed (`gzip`), encrypted (`age` or `gpg`) logical dumps (`pg_dump`) outside Supabase.
4. **Row Level Security (RLS) & Role Hardening:**
   - Every table in `public` has `ENABLE ROW LEVEL SECURITY` and `FORCE ROW LEVEL SECURITY` applied in every EF Core migration via `PostgresHardeningSql`.
   - Zero permissive policies are created for `anon` or `authenticated`, `REVOKE ALL` is executed against `PUBLIC`, `anon`, and `authenticated` on `public` tables, views, sequences, and functions, and `parabellum_worker` receives explicit DML-only grants and `parabellum_worker_dml` RLS policies.
   - Public sign-ups in Supabase Auth remain disabled; `sb_secret_...` (when used for private Storage backups) stays exclusively on the worker host.

## Consequences

- **Positive:** Zero public data exposure via PostgREST/Realtime even if the project URL and `sb_publishable_...` key become known; runtime worker blast radius is restricted to DML under `NOBYPASSRLS`; annual database growth stays within a few megabytes; clean exit path to any standard Postgres 15+ instance.
- **Negative / Mitigations:** Because Free tier projects lack automatic backups and can pause after 7 days of inactivity, the worker handles transient database unavailability gracefully and provides the `backup` CLI (`pg_dump` + `gzip` + `age`/`gpg`) for off-Supabase disaster recovery.
