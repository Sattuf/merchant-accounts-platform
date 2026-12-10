-- 0001_initial.sql — منصة حسابات التجار
-- PostgreSQL 17. Forward-only. Run inside a single transaction.
-- Every merchant-owned table carries merchant_id, and every cross-table reference is a composite FK
-- on (merchant_id, …) so one merchant's rows can never point at another's (L01, D2).
BEGIN;

-- ───────────── Shared types ─────────────
CREATE TYPE currency_code    AS ENUM ('USD', 'TRY', 'SYP', 'SYP_OLD', 'SYP_UNSPECIFIED');
CREATE TYPE entry_direction  AS ENUM ('Debit', 'Credit');
CREATE TYPE rate_policy      AS ENUM ('Buy', 'Sell', 'Mid', 'ByDirection', 'Manual');
CREATE TYPE rate_side        AS ENUM ('Buy', 'Sell');
CREATE TYPE statement_display_mode AS ENUM ('PerCurrency', 'Consolidated');
CREATE TYPE transaction_type AS ENUM ('OpeningBalance', 'CreditSale', 'CreditPurchase', 'PaymentReceived',
    'PaymentMade', 'SalesReturn', 'PurchaseReturn', 'Adjustment', 'ConversionLeg', 'Reversal');
CREATE TYPE transaction_status AS ENUM ('Draft', 'Posted', 'Reversed');
CREATE TYPE transaction_origin AS ENUM ('Manual', 'Extraction', 'Conversion', 'Reversal');
CREATE TYPE conversion_kind  AS ENUM ('Market', 'Redenomination');
CREATE TYPE document_status  AS ENUM ('Received', 'Unassigned', 'Assigned', 'Processing', 'Failed',
    'AwaitingReview', 'InReview', 'Approved', 'Rejected', 'Cancelled');
CREATE TYPE document_category AS ENUM ('LedgerPage', 'SalesInvoice', 'PurchaseInvoice', 'PaymentReceipt',
    'AccountSummary', 'HandwrittenNote', 'Other', 'Unknown');
CREATE TYPE statement_status AS ENUM ('Generated', 'Exported', 'Delivered', 'Superseded');
CREATE TYPE entry_resolution AS ENUM ('Pending', 'Approved', 'Rejected', 'Ignored');
CREATE TYPE risk_level       AS ENUM ('Low', 'Medium', 'High');

-- Generic guard: reject any UPDATE/DELETE (append-only tables).
CREATE FUNCTION trg_append_only() RETURNS trigger AS $$
BEGIN
    RAISE EXCEPTION '%.AppendOnly', TG_TABLE_NAME;
END $$ LANGUAGE plpgsql;

-- ───────────── Tenancy ─────────────
CREATE TABLE merchants (
    id                              uuid PRIMARY KEY,
    name                            text NOT NULL CHECK (length(trim(name)) > 0),
    default_rate_policy             rate_policy NOT NULL DEFAULT 'Mid',
    by_direction_on_receive         rate_side   NOT NULL DEFAULT 'Sell',
    by_direction_on_pay             rate_side   NOT NULL DEFAULT 'Buy',
    default_statement_display_mode  statement_display_mode NOT NULL DEFAULT 'PerCurrency',
    created_at                      timestamptz NOT NULL,
    created_by                      uuid NOT NULL
);

-- ───────────── Parties ─────────────
CREATE TABLE parties (
    id                       uuid PRIMARY KEY,
    merchant_id              uuid NOT NULL REFERENCES merchants(id),
    display_name             text NOT NULL CHECK (length(trim(display_name)) > 0),
    is_customer              boolean NOT NULL DEFAULT true,
    is_supplier              boolean NOT NULL DEFAULT false,
    rate_policy              rate_policy NULL,
    statement_display_mode   statement_display_mode NULL,
    created_at               timestamptz NOT NULL,
    UNIQUE (merchant_id, id),                       -- target of composite FKs (L01)
    CHECK (is_customer OR is_supplier)
);
CREATE INDEX ix_parties_merchant_name ON parties (merchant_id, display_name);

CREATE TABLE party_aliases (
    id                uuid PRIMARY KEY,
    merchant_id       uuid NOT NULL,
    party_id          uuid NOT NULL,
    alias             text NOT NULL,
    normalized_alias  text NOT NULL,
    FOREIGN KEY (merchant_id, party_id) REFERENCES parties (merchant_id, id),
    UNIQUE (merchant_id, party_id, normalized_alias)
);
CREATE INDEX ix_party_aliases_lookup ON party_aliases (merchant_id, normalized_alias);

-- ───────────── Currency (not merchant-owned) ─────────────
CREATE TABLE exchange_rate_quotes (
    id              uuid PRIMARY KEY,
    base_currency   currency_code NOT NULL,
    quote_currency  currency_code NOT NULL,
    buy_rate        numeric(20,8) NOT NULL,
    sell_rate       numeric(20,8) NOT NULL,
    quoted_at       timestamptz NOT NULL,
    source          text NOT NULL DEFAULT 'DamascusMarket' CHECK (source IN ('DamascusMarket')),
    entered_by      uuid NOT NULL,
    entered_at      timestamptz NOT NULL,
    superseded_by   uuid NULL REFERENCES exchange_rate_quotes(id),
    CHECK (buy_rate > 0 AND sell_rate >= buy_rate),                       -- C03
    CHECK (base_currency <> quote_currency),
    CHECK (base_currency  NOT IN ('SYP_UNSPECIFIED', 'SYP_OLD')),
    CHECK (quote_currency NOT IN ('SYP_UNSPECIFIED', 'SYP_OLD'))
);
CREATE INDEX ix_quotes_pair_time ON exchange_rate_quotes (base_currency, quote_currency, quoted_at DESC)
    WHERE superseded_by IS NULL;

-- Quotes are history: only superseded_by may be set, once.
CREATE FUNCTION trg_quotes_immutable() RETURNS trigger AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'RATE.QuoteImmutable'; END IF;
    IF OLD.superseded_by IS NOT NULL
       OR (NEW.base_currency, NEW.quote_currency, NEW.buy_rate, NEW.sell_rate, NEW.quoted_at, NEW.source, NEW.entered_by, NEW.entered_at)
          IS DISTINCT FROM
          (OLD.base_currency, OLD.quote_currency, OLD.buy_rate, OLD.sell_rate, OLD.quoted_at, OLD.source, OLD.entered_by, OLD.entered_at) THEN
        RAISE EXCEPTION 'RATE.QuoteImmutable';
    END IF;
    RETURN NEW;
END $$ LANGUAGE plpgsql;
CREATE TRIGGER quotes_immutable BEFORE UPDATE OR DELETE ON exchange_rate_quotes
    FOR EACH ROW EXECUTE FUNCTION trg_quotes_immutable();

-- ───────────── Documents ─────────────
CREATE TABLE documents (
    id                   uuid PRIMARY KEY,
    merchant_id          uuid NULL REFERENCES merchants(id),
    status               document_status NOT NULL,
    duplicate_suspected  boolean NOT NULL DEFAULT false,
    duplicate_of         uuid NULL REFERENCES documents(id),
    storage_key          text NOT NULL,
    mime_type            text NOT NULL,
    size_bytes           bigint NOT NULL CHECK (size_bytes > 0),
    sha256               char(64) NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    original_file_name   text NOT NULL,
    category             document_category NOT NULL DEFAULT 'Unknown',
    category_confidence  numeric(5,4) NULL CHECK (category_confidence BETWEEN 0 AND 1),
    classified_by        text NOT NULL DEFAULT 'Model' CHECK (classified_by IN ('Model', 'Accountant')),
    document_date        date NULL,
    received_at          timestamptz NOT NULL,
    source_channel       text NOT NULL,
    uploaded_by          uuid NOT NULL,
    closing_reason       text NULL,
    UNIQUE (merchant_id, id),
    CHECK (merchant_id IS NOT NULL OR status IN ('Received', 'Unassigned', 'Cancelled')),  -- X02
    CHECK (duplicate_of IS NULL OR duplicate_of <> id)
);
CREATE INDEX ix_documents_sha ON documents (sha256);                 -- duplicate detection works before assignment
CREATE INDEX ix_documents_merchant_sha ON documents (merchant_id, sha256) WHERE merchant_id IS NOT NULL;
CREATE INDEX ix_documents_queue ON documents (status, received_at);

-- X01: the original file never changes; documents are never deleted; merchant_id is set once.
CREATE FUNCTION trg_documents_guard() RETURNS trigger AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'X01.DocumentsAreEvidence'; END IF;
    IF (NEW.storage_key, NEW.sha256, NEW.size_bytes, NEW.mime_type, NEW.original_file_name, NEW.received_at, NEW.uploaded_by)
       IS DISTINCT FROM
       (OLD.storage_key, OLD.sha256, OLD.size_bytes, OLD.mime_type, OLD.original_file_name, OLD.received_at, OLD.uploaded_by) THEN
        RAISE EXCEPTION 'X01.OriginalFileImmutable';
    END IF;
    IF OLD.merchant_id IS NOT NULL AND NEW.merchant_id IS DISTINCT FROM OLD.merchant_id THEN
        RAISE EXCEPTION 'DOC.MerchantReassigned';
    END IF;
    RETURN NEW;
END $$ LANGUAGE plpgsql;
CREATE TRIGGER documents_guard BEFORE UPDATE OR DELETE ON documents
    FOR EACH ROW EXECUTE FUNCTION trg_documents_guard();

CREATE TABLE document_pages (
    id             uuid PRIMARY KEY,
    merchant_id    uuid NOT NULL,
    document_id    uuid NOT NULL,
    page_number    int  NOT NULL CHECK (page_number >= 1),
    width_px       int  NOT NULL CHECK (width_px > 0),
    height_px      int  NOT NULL CHECK (height_px > 0),
    rotation_deg   int  NOT NULL DEFAULT 0 CHECK (rotation_deg IN (0, 90, 180, 270)),
    FOREIGN KEY (merchant_id, document_id) REFERENCES documents (merchant_id, id),
    UNIQUE (document_id, page_number),
    UNIQUE (merchant_id, id)
);

CREATE TABLE document_assets (
    id            uuid PRIMARY KEY,
    merchant_id   uuid NOT NULL,
    page_id       uuid NOT NULL,
    kind          text NOT NULL CHECK (kind IN ('Original', 'Deskewed', 'Enhanced', 'Cropped', 'Thumbnail')),
    storage_key   text NOT NULL,
    created_at    timestamptz NOT NULL,
    FOREIGN KEY (merchant_id, page_id) REFERENCES document_pages (merchant_id, id)
);
CREATE UNIQUE INDEX ux_document_assets_original ON document_assets (page_id) WHERE kind = 'Original';
CREATE TRIGGER document_assets_append_only BEFORE UPDATE OR DELETE ON document_assets
    FOR EACH ROW EXECUTE FUNCTION trg_append_only();

CREATE TABLE processing_runs (
    id                 uuid PRIMARY KEY,
    merchant_id        uuid NOT NULL,
    document_id        uuid NOT NULL,
    pipeline_version   text NOT NULL,
    ocr_provider       text NULL,
    model              text NULL,
    prompt_version     text NULL,
    stages             jsonb NOT NULL DEFAULT '[]',   -- [{stage, succeeded, error, startedAt, endedAt}]
    started_at         timestamptz NOT NULL,
    completed_at       timestamptz NULL,
    succeeded          boolean NULL,
    FOREIGN KEY (merchant_id, document_id) REFERENCES documents (merchant_id, id),   -- X02: only assigned documents
    UNIQUE (merchant_id, id),
    CHECK ((completed_at IS NULL) = (succeeded IS NULL))
);

-- ───────────── Ledger ─────────────
CREATE TABLE account_transactions (
    id                         uuid PRIMARY KEY,
    merchant_id                uuid NOT NULL,
    party_id                   uuid NOT NULL,
    type                       transaction_type NOT NULL,
    direction                  entry_direction NOT NULL,
    amount                     numeric(19,4) NOT NULL CHECK (amount > 0),                -- C02
    currency                   currency_code NOT NULL CHECK (currency <> 'SYP_UNSPECIFIED'), -- C04 (drafts too: unresolved SYP stays in extraction)
    transaction_date           date NOT NULL,
    description                text NULL,
    lines                      jsonb NOT NULL DEFAULT '[]',
    status                     transaction_status NOT NULL,
    origin                     transaction_origin NOT NULL,
    source_extracted_entry_id  uuid NULL UNIQUE,                                          -- L07
    conversion_id              uuid NULL,
    reversal_of_id             uuid NULL UNIQUE,                                          -- L04
    reversed_by_id             uuid NULL UNIQUE,
    reversal_reason            text NULL,
    recorded_at                timestamptz NOT NULL,
    recorded_by                uuid NOT NULL,
    posted_at                  timestamptz NULL,
    posted_by                  uuid NULL,
    idempotency_key            varchar(128) NOT NULL,
    FOREIGN KEY (merchant_id, party_id) REFERENCES parties (merchant_id, id),                -- L01
    UNIQUE (merchant_id, idempotency_key),                                                   -- L08
    UNIQUE (merchant_id, id),
    UNIQUE (merchant_id, party_id, id),
    -- a reversal must reverse a transaction of the same merchant AND party
    FOREIGN KEY (merchant_id, party_id, reversal_of_id) REFERENCES account_transactions (merchant_id, party_id, id),
    FOREIGN KEY (merchant_id, party_id, reversed_by_id) REFERENCES account_transactions (merchant_id, party_id, id)
        DEFERRABLE INITIALLY DEFERRED,
    CHECK (type <> 'Adjustment' OR length(trim(coalesce(description, ''))) > 0),
    CHECK ((type = 'Reversal') = (reversal_of_id IS NOT NULL)),
    CHECK (type <> 'Reversal' OR length(trim(coalesce(reversal_reason, ''))) > 0),
    CHECK (type <> 'ConversionLeg' OR conversion_id IS NOT NULL),
    CHECK ((status = 'Draft') = (posted_at IS NULL) AND (posted_at IS NULL) = (posted_by IS NULL)),
    CHECK ((status = 'Reversed') = (reversed_by_id IS NOT NULL)),
    CHECK (type <> 'Reversal' OR status = 'Posted'),                                         -- L04: a reversal is never reversed
    CHECK (CASE type
        WHEN 'ConversionLeg' THEN origin = 'Conversion'
        WHEN 'Reversal'      THEN origin = 'Reversal'
        ELSE origin IN ('Manual', 'Extraction') END),
    CHECK ((origin = 'Extraction') = (source_extracted_entry_id IS NOT NULL)),
    -- L02: direction fixed by type
    CHECK (CASE type
        WHEN 'CreditSale'      THEN direction = 'Debit'
        WHEN 'CreditPurchase'  THEN direction = 'Credit'
        WHEN 'PaymentReceived' THEN direction = 'Credit'
        WHEN 'PaymentMade'     THEN direction = 'Debit'
        WHEN 'SalesReturn'     THEN direction = 'Credit'
        WHEN 'PurchaseReturn'  THEN direction = 'Debit'
        ELSE true END)
);
CREATE INDEX ix_tx_balance ON account_transactions (merchant_id, party_id, currency, transaction_date)
    WHERE status <> 'Draft';
CREATE INDEX ix_tx_conversion ON account_transactions (conversion_id) WHERE conversion_id IS NOT NULL;
-- L09: one active (posted, not reversed) opening balance per party & currency; a reversed one may be replaced
CREATE UNIQUE INDEX ux_tx_opening_balance ON account_transactions (merchant_id, party_id, currency)
    WHERE type = 'OpeningBalance' AND status = 'Posted';

CREATE TABLE currency_conversions (
    id                    uuid PRIMARY KEY,
    merchant_id           uuid NOT NULL,
    party_id              uuid NOT NULL,
    kind                  conversion_kind NOT NULL,
    source_amount         numeric(19,4) NOT NULL CHECK (source_amount > 0),
    source_currency       currency_code NOT NULL,
    target_amount         numeric(19,4) NOT NULL CHECK (target_amount > 0),
    target_currency       currency_code NOT NULL,
    rate_snapshot         jsonb NULL,                 -- frozen RateSnapshot; NULL for Redenomination (C05)
    related_payment_id    uuid NULL,
    description           text NOT NULL,
    conversion_date       date NOT NULL,
    status                transaction_status NOT NULL,
    posted_at             timestamptz NULL,
    posted_by             uuid NULL,
    reversed_at           timestamptz NULL,
    idempotency_key       varchar(128) NOT NULL,
    FOREIGN KEY (merchant_id, party_id) REFERENCES parties (merchant_id, id),
    FOREIGN KEY (merchant_id, party_id, related_payment_id) REFERENCES account_transactions (merchant_id, party_id, id),
    UNIQUE (merchant_id, idempotency_key),
    UNIQUE (merchant_id, id),
    UNIQUE (merchant_id, party_id, id),
    CHECK (source_currency <> target_currency),
    CHECK (source_currency <> 'SYP_UNSPECIFIED' AND target_currency <> 'SYP_UNSPECIFIED'),
    CHECK ((kind = 'Market') = (rate_snapshot IS NOT NULL)),
    CHECK (kind <> 'Market' OR (source_currency <> 'SYP_OLD' AND target_currency <> 'SYP_OLD')),
    CHECK (kind <> 'Redenomination' OR ARRAY[source_currency, target_currency] <@ ARRAY['SYP', 'SYP_OLD']::currency_code[]),
    CHECK ((status = 'Draft') = (posted_at IS NULL) AND (posted_at IS NULL) = (posted_by IS NULL)),
    CHECK ((status = 'Reversed') = (reversed_at IS NOT NULL))
);
CREATE INDEX ix_conversions_party ON currency_conversions (merchant_id, party_id);
-- a payment is settled by at most one active conversion
CREATE UNIQUE INDEX ux_conversion_payment ON currency_conversions (related_payment_id)
    WHERE related_payment_id IS NOT NULL AND status = 'Posted';

-- legs belong to a conversion of the same merchant and party
ALTER TABLE account_transactions
    ADD FOREIGN KEY (merchant_id, party_id, conversion_id) REFERENCES currency_conversions (merchant_id, party_id, id)
    DEFERRABLE INITIALLY DEFERRED;

CREATE TABLE transaction_documents (
    transaction_id  uuid NOT NULL,
    document_id     uuid NOT NULL,
    merchant_id     uuid NOT NULL,
    PRIMARY KEY (transaction_id, document_id),
    FOREIGN KEY (merchant_id, transaction_id) REFERENCES account_transactions (merchant_id, id),
    FOREIGN KEY (merchant_id, document_id)    REFERENCES documents (merchant_id, id)           -- L01
);
CREATE INDEX ix_transaction_documents_doc ON transaction_documents (merchant_id, document_id);

-- L03 / D9: a non-draft transaction is immutable. The only allowed change is Posted → Reversed,
-- setting reversed_by_id once. Drafts may be edited/deleted but cannot jump straight to Reversed.
CREATE FUNCTION trg_tx_immutable() RETURNS trigger AS $$
DECLARE
    probe account_transactions;
BEGIN
    IF TG_OP = 'DELETE' THEN
        IF OLD.status <> 'Draft' THEN RAISE EXCEPTION 'L03.PostedIsImmutable'; END IF;
        RETURN OLD;
    END IF;
    IF OLD.status = 'Draft' THEN
        IF NEW.status = 'Reversed' THEN RAISE EXCEPTION 'L04.NotPosted'; END IF;
        RETURN NEW;
    END IF;
    probe := NEW;
    probe.status := OLD.status;
    probe.reversed_by_id := OLD.reversed_by_id;
    IF probe IS DISTINCT FROM OLD THEN RAISE EXCEPTION 'L03.PostedIsImmutable'; END IF;
    IF NEW.status IS DISTINCT FROM OLD.status OR NEW.reversed_by_id IS DISTINCT FROM OLD.reversed_by_id THEN
        IF NOT (OLD.status = 'Posted' AND NEW.status = 'Reversed'
                AND OLD.reversed_by_id IS NULL AND NEW.reversed_by_id IS NOT NULL) THEN
            RAISE EXCEPTION 'L04.InvalidReversal';
        END IF;
    END IF;
    RETURN NEW;
END $$ LANGUAGE plpgsql;
CREATE TRIGGER tx_immutable BEFORE UPDATE OR DELETE ON account_transactions
    FOR EACH ROW EXECUTE FUNCTION trg_tx_immutable();

-- Posted conversions: only Posted → Reversed with reversed_at.
CREATE FUNCTION trg_conversion_immutable() RETURNS trigger AS $$
DECLARE
    probe currency_conversions;
BEGIN
    IF TG_OP = 'DELETE' THEN
        IF OLD.status <> 'Draft' THEN RAISE EXCEPTION 'L03.PostedIsImmutable'; END IF;
        RETURN OLD;
    END IF;
    IF OLD.status = 'Draft' THEN
        IF NEW.status = 'Reversed' THEN RAISE EXCEPTION 'L04.NotPosted'; END IF;
        RETURN NEW;
    END IF;
    probe := NEW;
    probe.status := OLD.status;
    probe.reversed_at := OLD.reversed_at;
    IF probe IS DISTINCT FROM OLD
       OR NOT (NEW.status = OLD.status AND NEW.reversed_at IS NOT DISTINCT FROM OLD.reversed_at
               OR (OLD.status = 'Posted' AND NEW.status = 'Reversed')) THEN
        RAISE EXCEPTION 'L03.PostedIsImmutable';
    END IF;
    RETURN NEW;
END $$ LANGUAGE plpgsql;
CREATE TRIGGER conversion_immutable BEFORE UPDATE OR DELETE ON currency_conversions
    FOR EACH ROW EXECUTE FUNCTION trg_conversion_immutable();

-- L05: at commit, a conversion has exactly two legs in two currencies with opposite directions,
-- and their status follows the conversion (posted together, reversed together).
CREATE FUNCTION trg_conversion_legs_consistent() RETURNS trigger AS $$
DECLARE
    conv_id uuid;
    c currency_conversions;
    legs int; currencies int; directions int; mismatched int;
BEGIN
    -- NEW has different columns per table; branch before touching table-specific fields.
    IF TG_TABLE_NAME = 'currency_conversions' THEN
        conv_id := NEW.id;
    ELSE
        conv_id := NEW.conversion_id;
    END IF;
    SELECT * INTO c FROM currency_conversions WHERE id = conv_id;
    IF NOT FOUND THEN RETURN NULL; END IF;
    SELECT count(*), count(DISTINCT currency), count(DISTINCT direction),
           count(*) FILTER (WHERE status <> c.status)
      INTO legs, currencies, directions, mismatched
      FROM account_transactions WHERE conversion_id = conv_id AND type = 'ConversionLeg';
    IF legs <> 2 OR currencies <> 2 OR directions <> 2 OR mismatched <> 0 THEN
        RAISE EXCEPTION 'L05.LegsInconsistent (conversion %)', conv_id;
    END IF;
    RETURN NULL;
END $$ LANGUAGE plpgsql;
CREATE CONSTRAINT TRIGGER conversion_legs_on_conversion AFTER INSERT OR UPDATE ON currency_conversions
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION trg_conversion_legs_consistent();
CREATE CONSTRAINT TRIGGER conversion_legs_on_leg AFTER INSERT OR UPDATE ON account_transactions
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.type = 'ConversionLeg')
    EXECUTE FUNCTION trg_conversion_legs_consistent();

-- Deleting a draft leg is allowed only together with its (draft) conversion.
CREATE FUNCTION trg_conversion_leg_deleted() RETURNS trigger AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM currency_conversions WHERE id = OLD.conversion_id) THEN
        RAISE EXCEPTION 'L05.LegManagedByConversion (conversion %)', OLD.conversion_id;
    END IF;
    RETURN NULL;
END $$ LANGUAGE plpgsql;
CREATE CONSTRAINT TRIGGER conversion_leg_deleted AFTER DELETE ON account_transactions
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (OLD.type = 'ConversionLeg')
    EXECUTE FUNCTION trg_conversion_leg_deleted();

-- ───────────── Extraction ─────────────
CREATE TABLE extraction_records (
    id                  uuid PRIMARY KEY,
    merchant_id         uuid NOT NULL,
    document_id         uuid NOT NULL,
    processing_run_id   uuid NOT NULL,
    version             int  NOT NULL CHECK (version >= 1),
    is_current          boolean NOT NULL,
    created_at          timestamptz NOT NULL,
    FOREIGN KEY (merchant_id, document_id) REFERENCES documents (merchant_id, id),
    FOREIGN KEY (merchant_id, processing_run_id) REFERENCES processing_runs (merchant_id, id),
    UNIQUE (document_id, version),
    UNIQUE (merchant_id, id)
);
-- Not deferrable: the Application clears is_current on the old version before inserting the new one.
CREATE UNIQUE INDEX ux_extraction_current ON extraction_records (document_id) WHERE is_current;

CREATE TABLE observations (
    id                    uuid PRIMARY KEY,
    merchant_id           uuid NOT NULL,
    extraction_record_id  uuid NOT NULL,
    text                  text NOT NULL,
    probable_meaning      text NULL,
    amount                numeric(19,4) NULL,
    currency              currency_code NULL,
    page_number           int NOT NULL CHECK (page_number >= 1),
    FOREIGN KEY (merchant_id, extraction_record_id) REFERENCES extraction_records (merchant_id, id),
    UNIQUE (merchant_id, id)
);
CREATE INDEX ix_observations_record ON observations (extraction_record_id);

-- Typed values live only in extracted_fields (three values each), never duplicated here.
CREATE TABLE extracted_entries (
    id                          uuid PRIMARY KEY,
    merchant_id                 uuid NOT NULL,
    extraction_record_id        uuid NOT NULL,
    party_name_raw              text NULL,
    matched_party_id            uuid NULL,
    match_candidates            uuid[] NOT NULL DEFAULT '{}',   -- no FK on arrays: Application passes only this merchant's parties (T11)
    written_balance             numeric(19,4) NULL,
    page_number                 int NOT NULL CHECK (page_number >= 1),
    line_number                 int NULL CHECK (line_number >= 1),
    items                       jsonb NOT NULL DEFAULT '[]',
    resolution                  entry_resolution NOT NULL DEFAULT 'Pending',
    resolution_reason           text NULL,
    posted_transaction_id       uuid NULL UNIQUE,                                     -- L07
    created_from_observation_id uuid NULL,
    created_manually_by         uuid NULL,
    FOREIGN KEY (merchant_id, extraction_record_id) REFERENCES extraction_records (merchant_id, id),
    FOREIGN KEY (merchant_id, matched_party_id) REFERENCES parties (merchant_id, id),
    FOREIGN KEY (merchant_id, posted_transaction_id) REFERENCES account_transactions (merchant_id, id),
    FOREIGN KEY (merchant_id, created_from_observation_id) REFERENCES observations (merchant_id, id),
    UNIQUE (merchant_id, id),
    CHECK (posted_transaction_id IS NULL OR resolution = 'Approved'),
    CHECK (resolution <> 'Rejected' OR length(trim(coalesce(resolution_reason, ''))) > 0),
    CHECK ((created_from_observation_id IS NULL) = (created_manually_by IS NULL))
);
CREATE INDEX ix_extracted_entries_record ON extracted_entries (extraction_record_id);

-- L07 from the transaction side: its source entry is of the same merchant.
ALTER TABLE account_transactions
    ADD FOREIGN KEY (merchant_id, source_extracted_entry_id) REFERENCES extracted_entries (merchant_id, id);

-- L07: both sides of the link agree (checked at commit). One function per table: PL/pgSQL plans each
-- condition as a whole, so reading a column that the other table lacks would fail at runtime.
CREATE FUNCTION trg_entry_link_from_entry() RETURNS trigger AS $$
BEGIN
    IF NEW.posted_transaction_id IS NOT NULL
       AND NOT EXISTS (SELECT 1 FROM account_transactions
                        WHERE id = NEW.posted_transaction_id AND source_extracted_entry_id = NEW.id) THEN
        RAISE EXCEPTION 'L07.LinkMismatch (entry %)', NEW.id;
    END IF;
    RETURN NULL;
END $$ LANGUAGE plpgsql;

CREATE FUNCTION trg_entry_link_from_tx() RETURNS trigger AS $$
BEGIN
    IF NEW.source_extracted_entry_id IS NOT NULL AND NEW.status <> 'Draft'
       AND NOT EXISTS (SELECT 1 FROM extracted_entries
                        WHERE id = NEW.source_extracted_entry_id AND posted_transaction_id = NEW.id) THEN
        RAISE EXCEPTION 'L07.LinkMismatch (transaction %)', NEW.id;
    END IF;
    RETURN NULL;
END $$ LANGUAGE plpgsql;

CREATE CONSTRAINT TRIGGER entry_posting_link_entry AFTER INSERT OR UPDATE ON extracted_entries
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION trg_entry_link_from_entry();
CREATE CONSTRAINT TRIGGER entry_posting_link_tx AFTER INSERT OR UPDATE ON account_transactions
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION trg_entry_link_from_tx();

-- An approved/rejected/ignored entry is final; only posted_transaction_id may be set afterwards, once.
CREATE FUNCTION trg_entry_final() RETURNS trigger AS $$
DECLARE
    probe extracted_entries;
BEGIN
    IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'X03.ExtractionIsEvidence'; END IF;
    IF OLD.resolution = 'Pending' THEN RETURN NEW; END IF;
    probe := NEW;
    probe.posted_transaction_id := OLD.posted_transaction_id;
    IF probe IS DISTINCT FROM OLD
       OR (OLD.posted_transaction_id IS NOT NULL AND NEW.posted_transaction_id IS DISTINCT FROM OLD.posted_transaction_id) THEN
        RAISE EXCEPTION 'ENTRY.Resolved';
    END IF;
    RETURN NEW;
END $$ LANGUAGE plpgsql;
CREATE TRIGGER entry_final BEFORE UPDATE OR DELETE ON extracted_entries
    FOR EACH ROW EXECUTE FUNCTION trg_entry_final();

CREATE TABLE extracted_fields (
    id                 uuid PRIMARY KEY,
    merchant_id        uuid NOT NULL,
    extracted_entry_id uuid NOT NULL,
    field_path         text NOT NULL,
    extracted_value    text NULL,      -- X03: never overwritten
    corrected_value    text NULL,
    approved_value     text NULL,
    bbox               jsonb NULL,     -- {x,y,w,h} in 0..1
    confidence         numeric(5,4) NULL CHECK (confidence BETWEEN 0 AND 1),
    confidence_source  text NULL CHECK (confidence_source IN ('Model', 'Ocr', 'Rule')),
    risk_level         risk_level NOT NULL,
    is_confirmed       boolean NOT NULL DEFAULT false,
    reviewed_by        uuid NULL,
    reviewed_at        timestamptz NULL,
    FOREIGN KEY (merchant_id, extracted_entry_id) REFERENCES extracted_entries (merchant_id, id),
    UNIQUE (extracted_entry_id, field_path),
    CHECK (is_confirmed = (reviewed_by IS NOT NULL AND reviewed_at IS NOT NULL))
);

-- X03: the extracted value is never overwritten, and fields are never deleted (no delete-and-reinsert).
CREATE FUNCTION trg_extracted_field_guard() RETURNS trigger AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'X03.ExtractionIsEvidence'; END IF;
    IF (NEW.extracted_value, NEW.field_path, NEW.extracted_entry_id, NEW.bbox, NEW.confidence, NEW.confidence_source)
       IS DISTINCT FROM
       (OLD.extracted_value, OLD.field_path, OLD.extracted_entry_id, OLD.bbox, OLD.confidence, OLD.confidence_source) THEN
        RAISE EXCEPTION 'X03.ExtractedValueImmutable';
    END IF;
    IF OLD.approved_value IS NOT NULL AND NEW.approved_value IS DISTINCT FROM OLD.approved_value THEN
        RAISE EXCEPTION 'X03.ApprovedValueImmutable';
    END IF;
    RETURN NEW;
END $$ LANGUAGE plpgsql;
CREATE TRIGGER extracted_field_guard BEFORE UPDATE OR DELETE ON extracted_fields
    FOR EACH ROW EXECUTE FUNCTION trg_extracted_field_guard();

CREATE TRIGGER extraction_records_no_delete BEFORE DELETE ON extraction_records
    FOR EACH ROW EXECUTE FUNCTION trg_append_only();
CREATE TRIGGER observations_append_only BEFORE UPDATE OR DELETE ON observations
    FOR EACH ROW EXECUTE FUNCTION trg_append_only();

-- ───────────── Statements ─────────────
CREATE TABLE generated_statements (
    id                            uuid PRIMARY KEY,
    merchant_id                   uuid NOT NULL,
    party_id                      uuid NOT NULL,
    period_from                   date NOT NULL,
    period_to                     date NOT NULL CHECK (period_to >= period_from),
    display_mode                  statement_display_mode NOT NULL,
    consolidation_currency        currency_code NULL CHECK (consolidation_currency IN ('USD', 'TRY', 'SYP')),
    snapshot                      jsonb NOT NULL,     -- includes consolidation lines and rates
    last_transaction_id_included  uuid NULL,
    included_transaction_count    int NOT NULL CHECK (included_transaction_count >= 0),
    pdf_storage_key               text NULL,
    xlsx_storage_key              text NULL,
    status                        statement_status NOT NULL,
    generated_at                  timestamptz NOT NULL,
    generated_by                  uuid NOT NULL,
    delivered_at                  timestamptz NULL,
    FOREIGN KEY (merchant_id, party_id) REFERENCES parties (merchant_id, id),
    FOREIGN KEY (merchant_id, party_id, last_transaction_id_included) REFERENCES account_transactions (merchant_id, party_id, id),
    CHECK ((display_mode = 'Consolidated') = (consolidation_currency IS NOT NULL)),
    CHECK (status <> 'Delivered' OR delivered_at IS NOT NULL),
    CHECK (status IN ('Generated', 'Superseded') OR pdf_storage_key IS NOT NULL OR xlsx_storage_key IS NOT NULL)
);
CREATE INDEX ix_statements_party ON generated_statements (merchant_id, party_id, generated_at DESC);

-- What was sent stays as it was: only status, file keys and delivered_at may change.
CREATE FUNCTION trg_statement_immutable() RETURNS trigger AS $$
DECLARE
    probe generated_statements;
BEGIN
    IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'STMT.Immutable'; END IF;
    probe := NEW;
    probe.status := OLD.status;
    probe.pdf_storage_key := OLD.pdf_storage_key;
    probe.xlsx_storage_key := OLD.xlsx_storage_key;
    probe.delivered_at := OLD.delivered_at;
    IF probe IS DISTINCT FROM OLD THEN RAISE EXCEPTION 'STMT.Immutable'; END IF;
    RETURN NEW;
END $$ LANGUAGE plpgsql;
CREATE TRIGGER statement_immutable BEFORE UPDATE OR DELETE ON generated_statements
    FOR EACH ROW EXECUTE FUNCTION trg_statement_immutable();

-- ───────────── Domain events (outbox + audit) ─────────────
-- merchant_id is NULL only for global events (rate quotes, documents not yet assigned).
CREATE TABLE domain_events (
    id            uuid PRIMARY KEY,
    merchant_id   uuid NULL REFERENCES merchants(id),
    event_type    text NOT NULL,
    aggregate_id  uuid NOT NULL,
    payload       jsonb NOT NULL,
    occurred_at   timestamptz NOT NULL,
    actor         uuid NULL,
    published_at  timestamptz NULL,
    CHECK (merchant_id IS NOT NULL OR event_type IN ('RateQuoteEntered', 'RateQuoteSuperseded', 'DocumentReceived',
                                                     'DocumentStatusChanged', 'DuplicateSuspected'))
);
CREATE INDEX ix_events_unpublished ON domain_events (occurred_at) WHERE published_at IS NULL;
CREATE INDEX ix_events_aggregate ON domain_events (aggregate_id, occurred_at);
CREATE INDEX ix_events_merchant ON domain_events (merchant_id, occurred_at) WHERE merchant_id IS NOT NULL;

-- Append-only: only published_at may be set, once.
CREATE FUNCTION trg_events_append_only() RETURNS trigger AS $$
DECLARE
    probe domain_events;
BEGIN
    IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'domain_events.AppendOnly'; END IF;
    probe := NEW;
    probe.published_at := OLD.published_at;
    IF probe IS DISTINCT FROM OLD OR OLD.published_at IS NOT NULL THEN
        RAISE EXCEPTION 'domain_events.AppendOnly';
    END IF;
    RETURN NEW;
END $$ LANGUAGE plpgsql;
CREATE TRIGGER events_append_only BEFORE UPDATE OR DELETE ON domain_events
    FOR EACH ROW EXECUTE FUNCTION trg_events_append_only();

COMMIT;
