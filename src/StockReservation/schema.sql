-- Applied at startup. Every statement is safe to run again.

-- sku uses the "C" collation so PostgreSQL sorts it byte by byte, exactly like
-- StringComparer.Ordinal in C#. Lock ordering depends on both sides agreeing.
CREATE TABLE IF NOT EXISTS stock_items (
    sku       text COLLATE "C" PRIMARY KEY,
    on_hand   bigint NOT NULL DEFAULT 0 CHECK (on_hand >= 0),
    reserved  bigint NOT NULL DEFAULT 0 CHECK (reserved >= 0),
    version   bigint NOT NULL DEFAULT 0,
    CONSTRAINT never_oversold CHECK (reserved <= on_hand)
);

CREATE TABLE IF NOT EXISTS reservations (
    id              uuid PRIMARY KEY,
    idempotency_key text NOT NULL UNIQUE,
    status          text NOT NULL DEFAULT 'pending'
                    CHECK (status IN ('pending', 'confirmed', 'released', 'expired')),
    created_at      timestamptz NOT NULL,
    expires_at      timestamptz NOT NULL,
    closed_at       timestamptz
);

CREATE INDEX IF NOT EXISTS reservations_pending_by_expiry
    ON reservations (expires_at) WHERE status = 'pending';

CREATE TABLE IF NOT EXISTS reservation_lines (
    reservation_id uuid NOT NULL REFERENCES reservations,
    sku            text COLLATE "C" NOT NULL REFERENCES stock_items,
    quantity       bigint NOT NULL CHECK (quantity > 0),
    PRIMARY KEY (reservation_id, sku)
);

-- The ledger. Each row says how one event changed the two counters of one SKU.
CREATE TABLE IF NOT EXISTS stock_movements (
    id             bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    sku            text COLLATE "C" NOT NULL REFERENCES stock_items,
    kind           text NOT NULL CHECK (kind IN ('receive', 'reserve', 'confirm', 'release', 'expire')),
    on_hand_delta  bigint NOT NULL,
    reserved_delta bigint NOT NULL,
    reservation_id uuid REFERENCES reservations,
    receipt_key    text UNIQUE,
    created_at     timestamptz NOT NULL DEFAULT now(),
    CHECK ((kind = 'receive') = (receipt_key IS NOT NULL)),
    CHECK ((kind = 'receive') = (reservation_id IS NULL))
);

CREATE OR REPLACE FUNCTION reject_ledger_change() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'stock_movements is append-only';
END $$;

CREATE OR REPLACE TRIGGER stock_movements_append_only
    BEFORE UPDATE OR DELETE OR TRUNCATE ON stock_movements
    FOR EACH STATEMENT EXECUTE FUNCTION reject_ledger_change();

CREATE OR REPLACE VIEW stock_from_ledger AS
SELECT i.sku,
       coalesce(sum(m.on_hand_delta), 0)::bigint  AS on_hand,
       coalesce(sum(m.reserved_delta), 0)::bigint AS reserved
FROM stock_items i LEFT JOIN stock_movements m USING (sku)
GROUP BY i.sku;

-- Rows appear here only if the counters disagree with the ledger.
CREATE OR REPLACE VIEW stock_drift AS
SELECT sku, i.on_hand, i.reserved,
       l.on_hand AS ledger_on_hand, l.reserved AS ledger_reserved
FROM stock_items i JOIN stock_from_ledger l USING (sku)
WHERE (i.on_hand, i.reserved) IS DISTINCT FROM (l.on_hand, l.reserved);

-- Operator tool: SELECT rebuild_stock_from_ledger(); returns the number of corrected SKUs.
-- The table lock holds back writers, which change counters and ledger in one transaction.
CREATE OR REPLACE FUNCTION rebuild_stock_from_ledger() RETURNS bigint LANGUAGE plpgsql AS $$
DECLARE corrected bigint;
BEGIN
    LOCK TABLE stock_items IN SHARE ROW EXCLUSIVE MODE;
    UPDATE stock_items i
    SET on_hand = d.ledger_on_hand, reserved = d.ledger_reserved, version = i.version + 1
    FROM stock_drift d WHERE d.sku = i.sku;
    GET DIAGNOSTICS corrected = ROW_COUNT;
    RETURN corrected;
END $$;
