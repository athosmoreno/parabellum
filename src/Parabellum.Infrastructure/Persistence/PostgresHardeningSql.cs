namespace Parabellum.Infrastructure.Persistence;

public static class PostgresHardeningSql
{
    public const string ApplyViewsFunctionsAndRlsSql = """
        -- 1. Low-egress SQL aggregate views (posted transactions only, excluding internal transfers, bill payments, and non-cashflow accounts)
        CREATE OR REPLACE VIEW public.v_monthly_cashflow_summary
        WITH (security_invoker = true, security_barrier = true) AS
        SELECT
            to_char(t.business_date, 'YYYY-MM') AS year_month,
            COALESCE(SUM(CASE WHEN t.status = 'posted' AND t.flow_type = 'income' THEN t.signed_amount ELSE 0 END), 0)::numeric(18,2) AS total_income,
            COALESCE(SUM(CASE
                WHEN t.status = 'posted' AND t.flow_type = 'expense' THEN ABS(t.signed_amount)
                WHEN t.status = 'posted' AND t.flow_type = 'refund' THEN -ABS(t.signed_amount)
                ELSE 0
            END), 0)::numeric(18,2) AS total_expenses,
            COUNT(*) FILTER (WHERE t.status = 'posted' AND t.flow_type IN ('income', 'expense', 'refund')) AS counted_transactions,
            COALESCE(SUM(CASE
                WHEN t.status = 'pending' AND t.flow_type = 'expense' THEN ABS(t.signed_amount)
                ELSE 0
            END), 0)::numeric(18,2) AS pending_expenses
        FROM public.transactions t
        INNER JOIN public.accounts a ON a.id = t.account_id
        WHERE a.account_type IN ('checking', 'savings', 'credit_card')
        GROUP BY to_char(t.business_date, 'YYYY-MM');

        CREATE OR REPLACE VIEW public.v_monthly_category_spending
        WITH (security_invoker = true, security_barrier = true) AS
        SELECT
            to_char(t.business_date, 'YYYY-MM') AS year_month,
            t.final_category_name AS category_name,
            COALESCE(SUM(CASE
                WHEN t.flow_type = 'expense' THEN ABS(t.signed_amount)
                WHEN t.flow_type = 'refund' THEN -ABS(t.signed_amount)
                ELSE 0
            END), 0)::numeric(18,2) AS net_spent,
            COUNT(*) AS transaction_count
        FROM public.transactions t
        INNER JOIN public.accounts a ON a.id = t.account_id
        WHERE t.status = 'posted'
          AND t.flow_type IN ('expense', 'refund')
          AND a.account_type IN ('checking', 'savings', 'credit_card')
        GROUP BY to_char(t.business_date, 'YYYY-MM'), t.final_category_name;

        CREATE OR REPLACE VIEW public.v_card_current_cycle
        WITH (security_invoker = true, security_barrier = true) AS
        SELECT
            a.id AS account_id,
            COALESCE(NULLIF(a.custom_alias, ''), a.name) AS display_name,
            a.institution_name,
            a.last_four_digits,
            a.balance AS current_balance,
            a.credit_limit,
            a.available_credit_limit,
            a.closing_day,
            a.due_day,
            a.current_balance_close_date,
            a.current_balance_due_date,
            COALESCE(SUM(CASE
                WHEN t.status = 'posted' AND t.flow_type = 'expense' AND t.business_date >= date_trunc('month', CURRENT_DATE)::date THEN ABS(t.signed_amount)
                WHEN t.status = 'posted' AND t.flow_type = 'refund' AND t.business_date >= date_trunc('month', CURRENT_DATE)::date THEN -ABS(t.signed_amount)
                ELSE 0
            END), 0)::numeric(18,2) AS current_month_spent
        FROM public.accounts a
        LEFT JOIN public.transactions t ON t.account_id = a.id
        WHERE a.account_type = 'credit_card' AND a.is_active = TRUE
        GROUP BY
            a.id,
            a.custom_alias,
            a.name,
            a.institution_name,
            a.last_four_digits,
            a.balance,
            a.credit_limit,
            a.available_credit_limit,
            a.closing_day,
            a.due_day,
            a.current_balance_close_date,
            a.current_balance_due_date;

        CREATE OR REPLACE VIEW public.v_upcoming_bills
        WITH (security_invoker = true, security_barrier = true) AS
        SELECT
            b.id AS bill_id,
            b.account_id,
            COALESCE(NULLIF(a.custom_alias, ''), a.name) AS card_name,
            a.institution_name,
            b.total_amount,
            b.minimum_payment_amount,
            b.closing_date,
            b.due_date,
            b.status
        FROM public.bills b
        INNER JOIN public.accounts a ON a.id = b.account_id
        WHERE b.status IN ('open', 'closed', 'overdue')
          AND (b.status = 'overdue' OR b.due_date >= (CURRENT_DATE - INTERVAL '7 days')::date)
        ORDER BY b.due_date ASC;

        -- 2. Database size monitoring function for Supabase 500 MB Free plan threshold alerts
        CREATE OR REPLACE FUNCTION public.fn_db_storage_stats()
        RETURNS TABLE (
            database_size_bytes bigint,
            transactions_count bigint,
            sync_runs_count bigint
        )
        LANGUAGE sql
        SECURITY INVOKER
        AS $$
            SELECT
                pg_database_size(current_database())::bigint AS database_size_bytes,
                (SELECT COUNT(*) FROM public.transactions)::bigint AS transactions_count,
                (SELECT COUNT(*) FROM public.sync_runs)::bigint AS sync_runs_count;
        $$;

        -- 3. Row Level Security (RLS) Deny-All Hardening for Supabase public roles (anon / authenticated)
        --    and least-privilege runtime role (parabellum_worker) with NOBYPASSRLS
        DO $$
        DECLARE
            tbl record;
        BEGIN
            -- Ensure roles exist in vanilla/Testcontainers PostgreSQL environments as well as Supabase
            IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'anon') THEN
                CREATE ROLE anon NOLOGIN;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'authenticated') THEN
                CREATE ROLE authenticated NOLOGIN;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'parabellum_worker') THEN
                CREATE ROLE parabellum_worker NOLOGIN NOBYPASSRLS;
            ELSE
                BEGIN
                    ALTER ROLE parabellum_worker NOBYPASSRLS;
                EXCEPTION WHEN insufficient_privilege THEN
                    -- Managed environments where the migration user lacks CREATEROLE must provision NOBYPASSRLS out-of-band.
                    NULL;
                END;
            END IF;

            FOR tbl IN
                SELECT tablename
                FROM pg_tables
                WHERE schemaname = 'public'
            LOOP
                EXECUTE format('ALTER TABLE public.%I ENABLE ROW LEVEL SECURITY;', tbl.tablename);
                EXECUTE format('ALTER TABLE public.%I FORCE ROW LEVEL SECURITY;', tbl.tablename);
            END LOOP;

            REVOKE ALL ON ALL TABLES IN SCHEMA public FROM PUBLIC, anon, authenticated;
            REVOKE ALL ON ALL SEQUENCES IN SCHEMA public FROM PUBLIC, anon, authenticated;
            REVOKE ALL ON ALL FUNCTIONS IN SCHEMA public FROM PUBLIC, anon, authenticated;
            REVOKE CREATE ON SCHEMA public FROM PUBLIC, anon, authenticated, parabellum_worker;

            ALTER DEFAULT PRIVILEGES IN SCHEMA public REVOKE ALL ON TABLES FROM PUBLIC, anon, authenticated;
            ALTER DEFAULT PRIVILEGES IN SCHEMA public REVOKE ALL ON SEQUENCES FROM PUBLIC, anon, authenticated;
            ALTER DEFAULT PRIVILEGES IN SCHEMA public REVOKE ALL ON FUNCTIONS FROM PUBLIC, anon, authenticated;

            GRANT USAGE ON SCHEMA public TO parabellum_worker;

            FOR tbl IN
                SELECT tablename
                FROM pg_tables
                WHERE schemaname = 'public'
                  AND tablename <> '__ef_migrations_history'
            LOOP
                EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE public.%I TO parabellum_worker;', tbl.tablename);
                EXECUTE format('DROP POLICY IF EXISTS parabellum_worker_dml ON public.%I;', tbl.tablename);
                EXECUTE format('CREATE POLICY parabellum_worker_dml ON public.%I FOR ALL TO parabellum_worker USING (true) WITH CHECK (true);', tbl.tablename);
            END LOOP;

            IF to_regclass('public.__ef_migrations_history') IS NOT NULL THEN
                REVOKE ALL ON TABLE public.__ef_migrations_history FROM PUBLIC, anon, authenticated, parabellum_worker;
            END IF;

            GRANT SELECT ON public.v_monthly_cashflow_summary TO parabellum_worker;
            GRANT SELECT ON public.v_monthly_category_spending TO parabellum_worker;
            GRANT SELECT ON public.v_card_current_cycle TO parabellum_worker;
            GRANT SELECT ON public.v_upcoming_bills TO parabellum_worker;
            GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO parabellum_worker;
            GRANT EXECUTE ON FUNCTION public.fn_db_storage_stats() TO parabellum_worker;
        END $$;
        """;

    public const string DropViewsAndFunctionsSql = """
        DROP FUNCTION IF EXISTS public.fn_db_storage_stats();
        DROP VIEW IF EXISTS public.v_upcoming_bills;
        DROP VIEW IF EXISTS public.v_card_current_cycle;
        DROP VIEW IF EXISTS public.v_monthly_category_spending;
        DROP VIEW IF EXISTS public.v_monthly_cashflow_summary;
        """;
}
