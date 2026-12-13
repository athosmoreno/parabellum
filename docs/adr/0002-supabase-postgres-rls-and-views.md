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
   - All domain tables live in `public` using standard PostgreSQL types (`uuid`, `varchar`, `text`, `numeric(18,2)`, `date`, `timestamptz`, `jsonb`) and `snake_case` naming (`EFCore.NamingConventions`).
   - All timestamps are persisted in UTC (`timestamptz`), while business dates (`business_date`, `closing_date`, `due_date`, `reference_date`) use `date` computed in `America/Sao_Paulo`.
2. **Dual Connection Strings (Supavisor Pooler vs. Direct):**
   - Runtime operations use `ConnectionStrings:Database` pointing to the Supavisor connection pooler (Session mode port `5432` recommended for persistent single-worker IPv4/IPv6 compatibility; Transaction mode port `6543` supported when prepared statement caching is disabled).
   - Schema migrations and logical backups use `ConnectionStrings:DirectDatabase` (falling back to `Database` when omitted).
3. **Storage & Egress Discipline:**
   - Do **not** store full raw Pluggy JSON responses or application logs in Postgres.
   - Rotate `sync_runs` rows older than 90 days automatically.
   - Create SQL views (`v_monthly_cashflow_summary`, `v_monthly_category_spending`, `v_card_current_cycle`, `v_upcoming_bills`) and `fn_db_storage_stats()` so bot queries and health checks transfer tiny aggregated rows rather than thousands of raw transactions.
4. **Row Level Security (RLS) Deny-All Hardening:**
   - Every table in `public` has `ENABLE ROW LEVEL SECURITY` and `FORCE ROW LEVEL SECURITY` applied in EF Core migrations.
   - Zero permissive policies are created for `anon` or `authenticated`, and `REVOKE ALL` is executed against `anon` and `authenticated` on `public` tables, views, sequences, and functions.
   - Public sign-ups in Supabase Auth remain disabled; `sb_secret_...` (when used for private Storage backups) stays exclusively on the worker host.

## Consequences

- **Positive:** Zero public data exposure via PostgREST/Realtime even if the project URL and `sb_publishable_...` key become known; annual database growth stays within a few megabytes; clean exit path to any standard Postgres 15+ instance.
- **Negative / Mitigations:** Because Free tier projects lack automatic backups and can pause after 7 days of inactivity, the worker handles transient database unavailability gracefully and exports periodic compressed logical backups outside Supabase (Phase 5).
