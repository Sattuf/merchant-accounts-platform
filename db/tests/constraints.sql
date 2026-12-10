-- db/tests/constraints.sql — runs after 0001_initial.sql on a fresh PostgreSQL 17 (CI job "database").
-- Part 1 commits a realistic scenario that must be ACCEPTED (incl. deferred constraint triggers at COMMIT).
-- Part 2 asserts that every invariant enforced by the schema REJECTS a violating statement.
\set ON_ERROR_STOP on
SET client_min_messages = notice;

-- ───────────── helpers ─────────────
CREATE FUNCTION pg_temp.tx(p_id uuid, p_merchant uuid, p_party uuid, p_type transaction_type, p_dir entry_direction,
    p_amount numeric, p_cur currency_code, p_status transaction_status DEFAULT 'Posted',
    p_origin transaction_origin DEFAULT 'Manual', p_conversion uuid DEFAULT NULL, p_reversal_of uuid DEFAULT NULL,
    p_source uuid DEFAULT NULL, p_date date DEFAULT '2026-12-10', p_key text DEFAULT NULL) RETURNS void AS $$
    INSERT INTO account_transactions (id, merchant_id, party_id, type, direction, amount, currency, transaction_date,
        description, status, origin, source_extracted_entry_id, conversion_id, reversal_of_id, reversal_reason,
        recorded_at, recorded_by, posted_at, posted_by, idempotency_key)
    VALUES (p_id, p_merchant, p_party, p_type, p_dir, p_amount, p_cur, p_date,
        CASE WHEN p_type = 'Adjustment' THEN 'adjustment' END, p_status, p_origin, p_source, p_conversion, p_reversal_of,
        CASE WHEN p_type = 'Reversal' THEN 'test reversal' END,
        now(), '00000000-0000-0000-0000-0000000000ff',
        CASE WHEN p_status <> 'Draft' THEN now() END,
        CASE WHEN p_status <> 'Draft' THEN '00000000-0000-0000-0000-0000000000ff'::uuid END,
        coalesce(p_key, p_id::text));
$$ LANGUAGE sql;

-- Runs stmt in a subtransaction, forces deferred constraints, and requires it to fail with the expected
-- SQLSTATE (e.g. 23514) or a message containing the expected text (e.g. 'L03.PostedIsImmutable').
-- stmt may hold several statements separated by ";<newline>" (setup + the violating one).
CREATE FUNCTION pg_temp.expect_error(label text, stmt text, expected text) RETURNS void AS $$
DECLARE
    part text;
BEGIN
    BEGIN
        FOREACH part IN ARRAY regexp_split_to_array(stmt, ';\s*\n') LOOP
            IF btrim(part) <> '' THEN EXECUTE part; END IF;
        END LOOP;
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'EXPECTED_FAILURE_NOT_RAISED';
    EXCEPTION WHEN OTHERS THEN
        IF SQLERRM = 'EXPECTED_FAILURE_NOT_RAISED' THEN
            RAISE EXCEPTION 'FAIL %: statement was accepted, expected %', label, expected;
        END IF;
        IF SQLSTATE <> expected AND position(expected IN SQLERRM) = 0 THEN
            RAISE EXCEPTION 'FAIL %: got [%] %, expected %', label, SQLSTATE, SQLERRM, expected;
        END IF;
        RAISE NOTICE 'ok  %', label;
    END;
END $$ LANGUAGE plpgsql;

-- ids: merchants a1/a2, parties b1 (a1) / b2 (a2), transactions c*, conversions 0c*, documents d*, user ff
-- ═════════════ Part 1: valid scenario ═════════════
BEGIN;
INSERT INTO merchants (id, name, created_at, created_by) VALUES
    ('00000000-0000-0000-0000-0000000000a1', 'متجر الأمل', now(), '00000000-0000-0000-0000-0000000000ff'),
    ('00000000-0000-0000-0000-0000000000a2', 'متجر آخر', now(), '00000000-0000-0000-0000-0000000000ff');
INSERT INTO parties (id, merchant_id, display_name, created_at) VALUES
    ('00000000-0000-0000-0000-0000000000b1', '00000000-0000-0000-0000-0000000000a1', 'أحمد', now()),
    ('00000000-0000-0000-0000-0000000000b2', '00000000-0000-0000-0000-0000000000a2', 'سامر', now());
INSERT INTO exchange_rate_quotes (id, base_currency, quote_currency, buy_rate, sell_rate, quoted_at, entered_by, entered_at)
VALUES ('00000000-0000-0000-0000-0000000000e1', 'USD', 'TRY', 34.00, 34.20, now(), '00000000-0000-0000-0000-0000000000ff', now());

-- Ahmad owes 100 USD and pays 3,410 TRY at 34.10 (design example)
SELECT pg_temp.tx('00000000-0000-0000-0000-0000000000c1', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'CreditSale', 'Debit', 100, 'USD', p_date => '2026-12-01');
SELECT pg_temp.tx('00000000-0000-0000-0000-0000000000c2', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'PaymentReceived', 'Credit', 3410, 'TRY');
INSERT INTO currency_conversions (id, merchant_id, party_id, kind, source_amount, source_currency, target_amount, target_currency,
    rate_snapshot, related_payment_id, description, conversion_date, status, posted_at, posted_by, idempotency_key)
VALUES ('00000000-0000-0000-0000-0000000000c0', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1',
    'Market', 3410, 'TRY', 100, 'USD', '{"pair":"USD/TRY","policy":"Manual","appliedRate":34.10,"isOverride":true}',
    '00000000-0000-0000-0000-0000000000c2', 'سُدِّد 100.00 $ بـ 3,410.00 ل.ت بسعر 34.10', '2026-12-10', 'Posted', now(),
    '00000000-0000-0000-0000-0000000000ff', 'conv-1');
SELECT pg_temp.tx('00000000-0000-0000-0000-0000000000c3', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'ConversionLeg', 'Debit', 3410, 'TRY', p_origin => 'Conversion', p_conversion => '00000000-0000-0000-0000-0000000000c0');
SELECT pg_temp.tx('00000000-0000-0000-0000-0000000000c4', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'ConversionLeg', 'Credit', 100, 'USD', p_origin => 'Conversion', p_conversion => '00000000-0000-0000-0000-0000000000c0');

-- a sale reversed by a Reversal (insert reversal, then mark the original)
SELECT pg_temp.tx('00000000-0000-0000-0000-0000000000c5', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'CreditSale', 'Debit', 50, 'USD');
SELECT pg_temp.tx('00000000-0000-0000-0000-0000000000c6', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'Reversal', 'Credit', 50, 'USD', p_origin => 'Reversal', p_reversal_of => '00000000-0000-0000-0000-0000000000c5');
UPDATE account_transactions SET status = 'Reversed', reversed_by_id = '00000000-0000-0000-0000-0000000000c6'
 WHERE id = '00000000-0000-0000-0000-0000000000c5';

-- opening balance and a redenomination conversion without a rate snapshot (C05)
SELECT pg_temp.tx('00000000-0000-0000-0000-0000000000c7', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'OpeningBalance', 'Debit', 50000, 'SYP_OLD', p_date => '2026-11-01');
INSERT INTO currency_conversions (id, merchant_id, party_id, kind, source_amount, source_currency, target_amount, target_currency,
    rate_snapshot, description, conversion_date, status, posted_at, posted_by, idempotency_key)
VALUES ('00000000-0000-0000-0000-0000000000c8', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1',
    'Redenomination', 50000, 'SYP_OLD', 500, 'SYP', NULL, 'تحويل 50,000 ل.س.ق إلى 500.00 ل.س', '2026-12-10', 'Posted', now(),
    '00000000-0000-0000-0000-0000000000ff', 'conv-2');
SELECT pg_temp.tx('00000000-0000-0000-0000-0000000000c9', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'ConversionLeg', 'Credit', 50000, 'SYP_OLD', p_origin => 'Conversion', p_conversion => '00000000-0000-0000-0000-0000000000c8');
SELECT pg_temp.tx('00000000-0000-0000-0000-0000000000ca', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'ConversionLeg', 'Debit', 500, 'SYP', p_origin => 'Conversion', p_conversion => '00000000-0000-0000-0000-0000000000c8');

-- document → processing run → extraction → approved entry → posted transaction (L07 link on both sides)
INSERT INTO documents (id, merchant_id, status, storage_key, mime_type, size_bytes, sha256, original_file_name, received_at, source_channel, uploaded_by)
VALUES ('00000000-0000-0000-0000-0000000000d1', '00000000-0000-0000-0000-0000000000a1', 'InReview', 'raw/1.jpg', 'image/jpeg', 1024,
    repeat('a', 64), 'page1.jpg', now(), 'upload', '00000000-0000-0000-0000-0000000000ff');
INSERT INTO processing_runs (id, merchant_id, document_id, pipeline_version, started_at)
VALUES ('00000000-0000-0000-0000-0000000000d2', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000d1', 'p-1', now());
INSERT INTO extraction_records (id, merchant_id, document_id, processing_run_id, version, is_current, created_at)
VALUES ('00000000-0000-0000-0000-0000000000d3', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000d1',
    '00000000-0000-0000-0000-0000000000d2', 1, true, now());
INSERT INTO extracted_entries (id, merchant_id, extraction_record_id, party_name_raw, matched_party_id, page_number, resolution)
VALUES ('00000000-0000-0000-0000-0000000000d4', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000d3',
    'احمد', '00000000-0000-0000-0000-0000000000b1', 1, 'Approved');
INSERT INTO extracted_fields (id, merchant_id, extracted_entry_id, field_path, extracted_value, corrected_value, approved_value, risk_level, is_confirmed, reviewed_by, reviewed_at)
VALUES ('00000000-0000-0000-0000-0000000000d5', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000d4',
    'amount', '1OO', '100', '100', 'High', true, '00000000-0000-0000-0000-0000000000ff', now());
SELECT pg_temp.tx('00000000-0000-0000-0000-0000000000cb', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'CreditSale', 'Debit', 100, 'USD', p_origin => 'Extraction', p_source => '00000000-0000-0000-0000-0000000000d4');
UPDATE extracted_entries SET posted_transaction_id = '00000000-0000-0000-0000-0000000000cb' WHERE id = '00000000-0000-0000-0000-0000000000d4';
INSERT INTO transaction_documents (transaction_id, document_id, merchant_id)
VALUES ('00000000-0000-0000-0000-0000000000cb', '00000000-0000-0000-0000-0000000000d1', '00000000-0000-0000-0000-0000000000a1');

-- statement lifecycle and an outbox event
INSERT INTO generated_statements (id, merchant_id, party_id, period_from, period_to, display_mode, snapshot,
    last_transaction_id_included, included_transaction_count, status, generated_at, generated_by)
VALUES ('00000000-0000-0000-0000-0000000000f1', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1',
    '2026-12-01', '2026-12-31', 'PerCurrency', '{"sections":[]}', '00000000-0000-0000-0000-0000000000c1', 1, 'Generated', now(),
    '00000000-0000-0000-0000-0000000000ff');
UPDATE generated_statements SET status = 'Exported', pdf_storage_key = 'statements/1.pdf' WHERE id = '00000000-0000-0000-0000-0000000000f1';
UPDATE generated_statements SET status = 'Delivered', delivered_at = now() WHERE id = '00000000-0000-0000-0000-0000000000f1';
UPDATE generated_statements SET status = 'Superseded' WHERE id = '00000000-0000-0000-0000-0000000000f1';
INSERT INTO domain_events (id, merchant_id, event_type, aggregate_id, payload, occurred_at)
VALUES ('00000000-0000-0000-0000-0000000000f2', '00000000-0000-0000-0000-0000000000a1', 'TransactionPosted',
    '00000000-0000-0000-0000-0000000000c1', '{}', now());
UPDATE domain_events SET published_at = now() WHERE id = '00000000-0000-0000-0000-0000000000f2';
COMMIT;

-- balances are computed, never stored: USD and TRY both settle to zero
DO $$
DECLARE usd numeric; try_ numeric;
BEGIN
    SELECT coalesce(sum(CASE direction WHEN 'Debit' THEN amount ELSE -amount END), 0) INTO usd
      FROM account_transactions WHERE party_id = '00000000-0000-0000-0000-0000000000b1' AND currency = 'USD' AND status <> 'Draft'
       AND id <> '00000000-0000-0000-0000-0000000000cb';
    SELECT coalesce(sum(CASE direction WHEN 'Debit' THEN amount ELSE -amount END), 0) INTO try_
      FROM account_transactions WHERE party_id = '00000000-0000-0000-0000-0000000000b1' AND currency = 'TRY' AND status <> 'Draft';
    IF usd <> 0 OR try_ <> 0 THEN RAISE EXCEPTION 'FAIL balances: USD=% TRY=%', usd, try_; END IF;
    RAISE NOTICE 'ok  scenario committed, balances USD=0 TRY=0';
END $$;

-- ═════════════ Part 2: violations must be rejected ═════════════
BEGIN;
SELECT pg_temp.expect_error('C02 amount must be > 0',
    $q$SELECT pg_temp.tx(gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'CreditSale', 'Debit', 0, 'USD')$q$, '23514');
SELECT pg_temp.expect_error('C03 sell >= buy > 0',
    $q$INSERT INTO exchange_rate_quotes (id, base_currency, quote_currency, buy_rate, sell_rate, quoted_at, entered_by, entered_at)
       VALUES (gen_random_uuid(), 'USD', 'TRY', 35, 34, now(), gen_random_uuid(), now())$q$, '23514');
SELECT pg_temp.expect_error('C03 quotes are history',
    $q$UPDATE exchange_rate_quotes SET buy_rate = 1 WHERE id = '00000000-0000-0000-0000-0000000000e1'$q$, 'RATE.QuoteImmutable');
SELECT pg_temp.expect_error('C04 SYP_UNSPECIFIED never stored as a transaction',
    $q$SELECT pg_temp.tx(gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'CreditSale', 'Debit', 5, 'SYP_UNSPECIFIED', 'Draft')$q$, '23514');
SELECT pg_temp.expect_error('C05 redenomination takes no rate',
    $q$INSERT INTO currency_conversions (id, merchant_id, party_id, kind, source_amount, source_currency, target_amount, target_currency,
       rate_snapshot, description, conversion_date, status, idempotency_key)
       VALUES (gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'Redenomination',
       100, 'SYP_OLD', 1, 'SYP', '{}', 'x', '2026-12-10', 'Draft', 'k-c05')$q$, '23514');
SELECT pg_temp.expect_error('C05 market conversion needs a rate',
    $q$INSERT INTO currency_conversions (id, merchant_id, party_id, kind, source_amount, source_currency, target_amount, target_currency,
       description, conversion_date, status, idempotency_key)
       VALUES (gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'Market',
       100, 'TRY', 3, 'USD', 'x', '2026-12-10', 'Draft', 'k-c05b')$q$, '23514');
SELECT pg_temp.expect_error('L01 party of another merchant',
    $q$SELECT pg_temp.tx(gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b2', 'CreditSale', 'Debit', 1, 'USD')$q$, '23503');
SELECT pg_temp.expect_error('L01 supporting document of another merchant',
    $q$INSERT INTO transaction_documents VALUES ('00000000-0000-0000-0000-0000000000c1', '00000000-0000-0000-0000-0000000000d1', '00000000-0000-0000-0000-0000000000a2')$q$, '23503');
SELECT pg_temp.expect_error('L01 reversal of another party''s transaction',
    $q$INSERT INTO parties (id, merchant_id, display_name, created_at) VALUES ('00000000-0000-0000-0000-0000000000b3', '00000000-0000-0000-0000-0000000000a1', 'خالد', now());
       SELECT pg_temp.tx(gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b3', 'Reversal', 'Credit', 100, 'USD', p_origin => 'Reversal', p_reversal_of => '00000000-0000-0000-0000-0000000000c1')$q$, '23503');
SELECT pg_temp.expect_error('L02 CreditSale must be Debit',
    $q$SELECT pg_temp.tx(gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'CreditSale', 'Credit', 1, 'USD')$q$, '23514');
SELECT pg_temp.expect_error('L03 posted amount is immutable',
    $q$UPDATE account_transactions SET amount = 1 WHERE id = '00000000-0000-0000-0000-0000000000c1'$q$, 'L03.PostedIsImmutable');
SELECT pg_temp.expect_error('L03 posted description is immutable',
    $q$UPDATE account_transactions SET description = 'x' WHERE id = '00000000-0000-0000-0000-0000000000c1'$q$, 'L03.PostedIsImmutable');
SELECT pg_temp.expect_error('L03 posted transaction cannot be deleted',
    $q$DELETE FROM account_transactions WHERE id = '00000000-0000-0000-0000-0000000000c1'$q$, 'L03.PostedIsImmutable');
SELECT pg_temp.expect_error('L03 posted conversion is immutable',
    $q$UPDATE currency_conversions SET target_amount = 1 WHERE id = '00000000-0000-0000-0000-0000000000c0'$q$, 'L03.PostedIsImmutable');
SELECT pg_temp.expect_error('L04 reversed only once',
    $q$SELECT pg_temp.tx(gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'Reversal', 'Credit', 50, 'USD', p_origin => 'Reversal', p_reversal_of => '00000000-0000-0000-0000-0000000000c5')$q$, '23505');
SELECT pg_temp.expect_error('L04 a reversal is never reversed',
    $q$UPDATE account_transactions SET status = 'Reversed', reversed_by_id = '00000000-0000-0000-0000-0000000000c1' WHERE id = '00000000-0000-0000-0000-0000000000c6'$q$, '23514');
SELECT pg_temp.expect_error('L04 Reversed requires reversed_by_id',
    $q$UPDATE account_transactions SET status = 'Reversed' WHERE id = '00000000-0000-0000-0000-0000000000c1'$q$, 'L04.InvalidReversal');
SELECT pg_temp.expect_error('L04 draft cannot jump to Reversed',
    $q$SELECT pg_temp.tx('00000000-0000-0000-0000-00000000dd01', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'CreditSale', 'Debit', 1, 'USD', 'Draft');
       UPDATE account_transactions SET status = 'Reversed', reversed_by_id = '00000000-0000-0000-0000-0000000000c1' WHERE id = '00000000-0000-0000-0000-00000000dd01'$q$, 'L04.NotPosted');
SELECT pg_temp.expect_error('L05 conversion needs exactly two legs',
    $q$INSERT INTO currency_conversions (id, merchant_id, party_id, kind, source_amount, source_currency, target_amount, target_currency,
       rate_snapshot, description, conversion_date, status, idempotency_key)
       VALUES ('00000000-0000-0000-0000-00000000cc01', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'Market',
       341, 'TRY', 10, 'USD', '{}', 'x', '2026-12-10', 'Draft', 'k-l05');
       SELECT pg_temp.tx(gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'ConversionLeg', 'Debit', 341, 'TRY', 'Draft', 'Conversion', '00000000-0000-0000-0000-00000000cc01')$q$, 'L05.LegsInconsistent');
SELECT pg_temp.expect_error('L05 a leg is not deleted alone',
    $q$DELETE FROM account_transactions WHERE id = '00000000-0000-0000-0000-0000000000c3'$q$, 'L03.PostedIsImmutable');
SELECT pg_temp.expect_error('L05 one active conversion per payment',
    $q$INSERT INTO currency_conversions (id, merchant_id, party_id, kind, source_amount, source_currency, target_amount, target_currency,
       rate_snapshot, related_payment_id, description, conversion_date, status, posted_at, posted_by, idempotency_key)
       VALUES (gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'Market',
       3410, 'TRY', 100, 'USD', '{}', '00000000-0000-0000-0000-0000000000c2', 'x', '2026-12-10', 'Posted', now(), gen_random_uuid(), 'k-l05b')$q$, '23505');
SELECT pg_temp.expect_error('L07 entry posted once (unique source)',
    $q$SELECT pg_temp.tx(gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'CreditSale', 'Debit', 100, 'USD', p_origin => 'Extraction', p_source => '00000000-0000-0000-0000-0000000000d4')$q$, '23505');
SELECT pg_temp.expect_error('L07 both sides of the link agree',
    $q$INSERT INTO extracted_entries (id, merchant_id, extraction_record_id, page_number, resolution)
       VALUES ('00000000-0000-0000-0000-00000000ee01', '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000d3', 1, 'Approved');
       SELECT pg_temp.tx(gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'CreditSale', 'Debit', 5, 'USD', p_origin => 'Extraction', p_source => '00000000-0000-0000-0000-00000000ee01')$q$, 'L07.LinkMismatch');
SELECT pg_temp.expect_error('L08 idempotency key unique per merchant',
    $q$SELECT pg_temp.tx(gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'CreditSale', 'Debit', 1, 'USD', p_key => '00000000-0000-0000-0000-0000000000c1')$q$, '23505');
SELECT pg_temp.expect_error('L09 one active opening balance per party and currency',
    $q$SELECT pg_temp.tx(gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000b1', 'OpeningBalance', 'Debit', 1, 'SYP_OLD', p_date => '2026-11-01')$q$, '23505');
SELECT pg_temp.expect_error('X01 original file is immutable',
    $q$UPDATE documents SET sha256 = repeat('b', 64) WHERE id = '00000000-0000-0000-0000-0000000000d1'$q$, 'X01.OriginalFileImmutable');
SELECT pg_temp.expect_error('X01 documents are never deleted',
    $q$DELETE FROM documents WHERE id = '00000000-0000-0000-0000-0000000000d1'$q$, 'X01.DocumentsAreEvidence');
SELECT pg_temp.expect_error('X01 merchant assigned once',
    $q$UPDATE documents SET merchant_id = '00000000-0000-0000-0000-0000000000a2' WHERE id = '00000000-0000-0000-0000-0000000000d1'$q$, 'DOC.MerchantReassigned');
SELECT pg_temp.expect_error('X02 no processing without a merchant (status)',
    $q$INSERT INTO documents (id, status, storage_key, mime_type, size_bytes, sha256, original_file_name, received_at, source_channel, uploaded_by)
       VALUES (gen_random_uuid(), 'Processing', 'k', 'image/png', 1, repeat('c', 64), 'f', now(), 'upload', gen_random_uuid())$q$, '23514');
SELECT pg_temp.expect_error('X02 no processing run for an unassigned document',
    $q$INSERT INTO documents (id, status, storage_key, mime_type, size_bytes, sha256, original_file_name, received_at, source_channel, uploaded_by)
       VALUES ('00000000-0000-0000-0000-00000000d0d0', 'Received', 'k', 'image/png', 1, repeat('c', 64), 'f', now(), 'upload', gen_random_uuid());
       INSERT INTO processing_runs (id, merchant_id, document_id, pipeline_version, started_at)
       VALUES (gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-00000000d0d0', 'p', now())$q$, '23503');
SELECT pg_temp.expect_error('X03 extracted value never overwritten',
    $q$UPDATE extracted_fields SET extracted_value = '100' WHERE id = '00000000-0000-0000-0000-0000000000d5'$q$, 'X03.ExtractedValueImmutable');
SELECT pg_temp.expect_error('X03 fields are not deleted',
    $q$DELETE FROM extracted_fields WHERE id = '00000000-0000-0000-0000-0000000000d5'$q$, 'X03.ExtractionIsEvidence');
SELECT pg_temp.expect_error('X04 resolved entry is final',
    $q$UPDATE extracted_entries SET resolution = 'Rejected', resolution_reason = 'x' WHERE id = '00000000-0000-0000-0000-0000000000d4'$q$, 'ENTRY.Resolved');
SELECT pg_temp.expect_error('X05 matched party of another merchant',
    $q$INSERT INTO extracted_entries (id, merchant_id, extraction_record_id, matched_party_id, page_number)
       VALUES (gen_random_uuid(), '00000000-0000-0000-0000-0000000000a1', '00000000-0000-0000-0000-0000000000d3', '00000000-0000-0000-0000-0000000000b2', 1)$q$, '23503');
SELECT pg_temp.expect_error('STMT sent snapshot is immutable',
    $q$UPDATE generated_statements SET snapshot = '{}' WHERE id = '00000000-0000-0000-0000-0000000000f1'$q$, 'STMT.Immutable');
SELECT pg_temp.expect_error('EVENTS append-only',
    $q$DELETE FROM domain_events WHERE id = '00000000-0000-0000-0000-0000000000f2'$q$, 'domain_events.AppendOnly');
SELECT pg_temp.expect_error('EVENTS merchant required for merchant events',
    $q$INSERT INTO domain_events (id, event_type, aggregate_id, payload, occurred_at) VALUES (gen_random_uuid(), 'TransactionPosted', gen_random_uuid(), '{}', now())$q$, '23514');
ROLLBACK;

\echo 'All database constraint tests passed.'
