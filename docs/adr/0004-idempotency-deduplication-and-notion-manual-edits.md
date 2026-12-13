# ADR 0004: Two-Level Transaction Idempotency, Non-Double-Counting Flows, and Notion Manual Category Protection

- **Status:** Accepted
- **Date:** 2026-12-12

## Context

Financial data synced through Open Finance exhibits real-world edge cases:
- Running synchronization repeatedly must never duplicate database rows or Notion pages.
- Pending card or bank transactions (`PENDING`) settle into `POSTED` transactions later; occasionally an institution modifies the amount slightly or assigns a new Pluggy transaction ID upon settlement.
- Paying a credit card bill from a checking account creates both a debit on the checking account and a payment credit on the card/bill, while self-transfers (Pix/TED between the user's own accounts) create matching debit and credit legs. Counting these as expenses or income artificially inflates monthly totals.
- Because Notion is the primary UI, changing a transaction's `Categoria` select property in Notion must never be overwritten by subsequent Pluggy syncs or YAML rule re-applications.

## Decision

1. **Two-Level Transaction Upsert & Reconciliation:**
   - **Primary key match:** `pluggy_transaction_id` (unique index `ux_transactions_pluggy_tx_id`). Existing rows update status (`pending` → `posted`), amount, currency, bill association (clearing stale links when omitted), and timestamps in place.
   - **Pending-to-Posted fallback hash match:** Each transaction computes `dedup_hash = SHA256(account_id | signed_amount | normalized_merchant | normalized_description)` (with trailing installment tokens stripped and text normalized to uppercase ASCII alphanumeric). When a new `POSTED` transaction arrives with an unseen `pluggy_transaction_id`, the sync checks for an unmatched `pending` transaction on the same `account_id` and `currency_code` within an asymmetric settlement window (`-1..+3 days` relative to the pending `business_date`) with compatible bill/installment metadata and matching `dedup_hash` (or unique `signed_amount + normalized_merchant` when merchant is non-generic). If uniquely matched and absent from the active pending batch, it promotes that row in place (preserving its local `UUID` and `notion_page_id`) and updates `pluggy_transaction_id` and the active lookup dictionary.
   - **Initial History Watermark:** Incremental lookback (`fromDate`) only activates per account once `accounts.initial_history_completed = true` is persisted after a non-truncated full-history fetch.
2. **Explicit `flow_type` Classification to Prevent Double Counting:**
   - Every transaction is classified into `income`, `expense`, `internal_transfer`, `bill_payment`, `refund`, or `non_cashflow` (used for `investment` and `loan` accounts).
   - `internal_transfer`, `bill_payment`, and `non_cashflow` remain stored in Postgres and synced to Notion for full auditability, but all SQL aggregate views, `/mes`, `/hoje`, and daily summaries exclude them from income and expense totals.
3. **Category Precedence & Bidirectional Notion Manual Edit Protection:**
   - Precedence order: `manual_notion` / `manual_cli` > YAML rules (`rule`) > Pluggy category (`pluggy`) > `"Outros"`.
   - Before pushing local changes to Notion, `NotionSyncService` queries the Notion *Transações* data source for pages with `last_edited_time > last_pull_cursor`. Any page whose `Categoria` differs from the last pushed category (or has `Categoria Manual` checked) updates `final_category_name` in Postgres with `category_source = 'manual_notion'` and locks `Categoria Manual = true`.

## Consequences

- **Positive:** Re-running `sync` is strictly idempotent; pending purchases do not leave ghost duplicates in Notion when posted; monthly cashflow totals reflect true spending; manual categorization in Notion works naturally via the standard `Categoria` column.
- **Negative:** Two truly identical purchases at the exact same merchant for the exact same amount while one settles with a changed ID require tracking batch occurrence counts so legitimate twin purchases on the same day are not collapsed into one row.
