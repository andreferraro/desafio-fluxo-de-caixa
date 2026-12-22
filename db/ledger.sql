BEGIN;

CREATE TABLE IF NOT EXISTS ledger_entries (
    id uuid PRIMARY KEY,
    merchant_id text NOT NULL,
    idempotency_key uuid NOT NULL,
    business_date date NOT NULL,
    direction text NOT NULL CHECK (direction IN ('CREDIT', 'DEBIT')),
    amount_minor bigint NOT NULL CHECK (amount_minor BETWEEN 1 AND 999999999999999),
    created_at timestamptz NOT NULL DEFAULT now(),
    UNIQUE (merchant_id, idempotency_key)
);

CREATE INDEX IF NOT EXISTS ledger_entries_by_merchant_day
    ON ledger_entries (merchant_id, business_date, id);

CREATE TABLE IF NOT EXISTS ledger_outbox (
    entry_id uuid PRIMARY KEY REFERENCES ledger_entries(id),
    created_at timestamptz NOT NULL DEFAULT now(),
    next_attempt_at timestamptz NOT NULL DEFAULT now(),
    attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
    lease_token uuid,
    delivered_at timestamptz
);

CREATE INDEX IF NOT EXISTS ledger_outbox_dispatch
    ON ledger_outbox (next_attempt_at, entry_id) WHERE delivered_at IS NULL;

COMMIT;
