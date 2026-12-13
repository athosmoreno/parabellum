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
   - **Primary key match:** `pluggy_transaction_id` (unique index `ux_transactions_pluggy_tx_id`). Existing rows update status (`pending` → `posted`), amount, bill association, and timestamps in place.
   - **Pending-to-Posted fallback hash match:** Each transaction computes `dedup_hash = SHA256(account_id | business_date_bucket | signed_amount | normalized_description)`. When a new `POSTED` transaction arrives with an unseen `pluggy_transaction_id`, the sync checks for an unmatched `pending` transaction on the same `account_id` within `±3 days` sharing the same amount and normalized merchant/description; if found and absent from the active pending batch, it promotes that row in place (preserving its local `UUID` and `notion_page_id`) and updates `pluggy_transaction_id`.
2. **Explicit `flow_type` Classification to Prevent Double Counting:**
   - Every transaction is classified into `income`, `expense`, `internal_transfer`, `bill_payment`, or `refund`.
   - `internal_transfer` and `bill_payment` remain stored in Postgres and synced to Notion for full auditability, but all SQL aggregate views, `/mes`, `/hoje`, and daily summaries exclude them from income and expense totals.
3. **Category Precedence & Bidirectional Notion Manual Edit Protection:**
   - Precedence order: `manual_notion` / `manual_cli` > YAML rules (`rule`) > Pluggy category (`pluggy`) > `"Outros"`.
   - Before pushing local changes to Notion, `NotionSyncService` queries the Notion *Transações* data source for pages with `last_edited_time > last_pull_cursor`. Any page whose `Categoria` differs from the last pushed category (or has `Categoria Manual` checked) updates `final_category_name` in Postgres with `category_source = 'manual_notion'` and locks `Categoria Manual = true`.

## Consequences

- **Positive:** Re-running `sync` is strictly idempotent; pending purchases do not leave ghost duplicates in Notion when posted; monthly cashflow totals reflect true spending; manual categorization in Notion works naturally via the standard `Categoria` column.
- **Negative:** Two truly identical purchases at the exact same merchant for the exact same amount while one settles with a changed ID require tracking batch occurrence counts so legitimate twin purchases on the same day are not collapsed into one row.
