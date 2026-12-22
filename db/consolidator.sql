BEGIN;

CREATE TABLE IF NOT EXISTS projection_inbox (
    event_id uuid PRIMARY KEY,
    merchant_id text NOT NULL,
    business_date date NOT NULL,
    direction text NOT NULL CHECK (direction IN ('CREDIT', 'DEBIT')),
    amount_minor bigint NOT NULL CHECK (amount_minor BETWEEN 1 AND 999999999999999),
    processed_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS daily_totals (
    merchant_id text NOT NULL,
    business_date date NOT NULL,
    credit_minor numeric(30,0) NOT NULL DEFAULT 0 CHECK (credit_minor >= 0),
    debit_minor numeric(30,0) NOT NULL DEFAULT 0 CHECK (debit_minor >= 0),
    entry_count bigint NOT NULL DEFAULT 0 CHECK (entry_count >= 0),
    updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (merchant_id, business_date)
);

COMMIT;
