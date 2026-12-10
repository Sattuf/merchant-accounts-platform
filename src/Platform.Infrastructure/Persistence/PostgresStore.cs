using System.Data;
using Npgsql;
using Platform.Application;
using Platform.Domain.SharedKernel;

namespace Platform.Infrastructure.Persistence;

/// <summary>PostgreSQL store (ADR-004). One connection and one READ COMMITTED transaction per session; party rows are locked for ledger work.</summary>
public sealed class PostgresStore(NpgsqlDataSource dataSource) : IPlatformStore
{
    public async Task<IStoreSession> BeginAsync(UserId? actor, CancellationToken ct = default)
    {
        var connection = await dataSource.OpenConnectionAsync(ct);
        try
        {
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            return new StoreSession(new PgSession(connection, transaction), actor);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}

/// <summary>Database errors as domain errors: trigger messages carry the invariant code; unique indexes map to their invariant.</summary>
internal static class PgErrors
{
    public static Exception Translate(PostgresException e)
    {
        string code = e.SqlState switch
        {
            PostgresErrorCodes.RaiseException => e.MessageText.Split(' ', '(')[0],
            PostgresErrorCodes.UniqueViolation => e.ConstraintName switch
            {
                { } n when n.Contains("idempotency_key", StringComparison.Ordinal) => "L08.DuplicateKey",
                "ux_tx_opening_balance" => "L09.DuplicateOpeningBalance",
                { } n when n.Contains("source_extracted_entry_id", StringComparison.Ordinal) => "L07.DuplicateSource",
                { } n when n.Contains("reversal_of_id", StringComparison.Ordinal) => "L04.AlreadyReversed",
                "ux_conversion_payment" => "CONV.PaymentAlreadySettled",
                "ux_users_email" => "AUTH.EmailTaken",
                "ux_extraction_current" => "EXT.TwoCurrentVersions",
                _ => "DB.UniqueViolation",
            },
            PostgresErrorCodes.ForeignKeyViolation => "L01.CrossReference",
            PostgresErrorCodes.CheckViolation => "DB.CheckViolation",
            PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected => "DB.Retry",
            _ => "",
        };
        return code.Length == 0
            ? e
            : new DomainException(new DomainError(code, $"{e.MessageText}{(e.ConstraintName is { } c ? $" [{c}]" : "")}"));
    }
}

internal sealed class PgSession(NpgsqlConnection connection, NpgsqlTransaction transaction) : IRowSession
{
    private NpgsqlTransaction? _transaction = transaction;

    // ───── plumbing ─────
    private NpgsqlCommand Command(string sql, (string Name, object? Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, _transaction);
        foreach (var (name, value) in parameters)
        {
            // timestamptz accepts only UTC offsets from Npgsql; the instant is what matters.
            command.Parameters.AddWithValue(name, value switch { null => DBNull.Value, DateTimeOffset t => t.ToUniversalTime(), _ => value });
        }
        return command;
    }

    private async Task ExecAsync(string sql, CancellationToken ct, params (string, object?)[] parameters)
    {
        await using var command = Command(sql, parameters);
        try { await command.ExecuteNonQueryAsync(ct); }
        catch (PostgresException e) { throw PgErrors.Translate(e); }
    }

    private async Task<List<T>> QueryAsync<T>(string sql, Func<Row, T> map, CancellationToken ct, params (string, object?)[] parameters)
    {
        await using var command = Command(sql, parameters);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            var result = new List<T>();
            var row = new Row(reader);
            while (await reader.ReadAsync(ct)) result.Add(map(row));
            return result;
        }
        catch (PostgresException e) { throw PgErrors.Translate(e); }
    }

    private async Task<T?> SingleAsync<T>(string sql, Func<Row, T> map, CancellationToken ct, params (string, object?)[] parameters) where T : class =>
        (await QueryAsync(sql, map, ct, parameters)).FirstOrDefault();

    /// <summary>Named column access with the types Npgsql reads natively.</summary>
    private sealed class Row(NpgsqlDataReader r)
    {
        private int O(string name) => r.GetOrdinal(name);
        private bool Null(string name) => r.IsDBNull(O(name));
        public Guid G(string n) => r.GetGuid(O(n));
        public Guid? GN(string n) => Null(n) ? null : r.GetGuid(O(n));
        public string S(string n) => r.GetString(O(n));
        public string? SN(string n) => Null(n) ? null : r.GetString(O(n));
        public decimal D(string n) => r.GetDecimal(O(n));
        public decimal? DN(string n) => Null(n) ? null : r.GetDecimal(O(n));
        public int I(string n) => r.GetInt32(O(n));
        public int? IN(string n) => Null(n) ? null : r.GetInt32(O(n));
        public long L(string n) => r.GetInt64(O(n));
        public bool B(string n) => r.GetBoolean(O(n));
        public bool? BN(string n) => Null(n) ? null : r.GetBoolean(O(n));
        public DateTimeOffset T(string n) => r.GetFieldValue<DateTimeOffset>(O(n));
        public DateTimeOffset? TN(string n) => Null(n) ? null : r.GetFieldValue<DateTimeOffset>(O(n));
        public DateOnly Date(string n) => r.GetFieldValue<DateOnly>(O(n));
        public DateOnly? DateN(string n) => Null(n) ? null : r.GetFieldValue<DateOnly>(O(n));
        public Guid[] GA(string n) => r.GetFieldValue<Guid[]>(O(n));
    }

    public async Task CommitAsync(CancellationToken ct)
    {
        if (_transaction is null) return;
        try { await _transaction.CommitAsync(ct); }
        catch (PostgresException e) { throw PgErrors.Translate(e); }   // deferred constraint triggers (L05, L07) fire here
        await _transaction.DisposeAsync();
        _transaction = null;   // later reads on this session run outside a transaction
    }

    public async ValueTask DisposeAsync()
    {
        if (_transaction is not null) await _transaction.DisposeAsync();   // rollback when not committed
        await connection.DisposeAsync();
    }

    // ───── Identity ─────
    private const string UserCols = "id, email, display_name, password_hash, totp_secret, pending_totp_secret, is_active, is_platform_admin, created_at, last_login_at";
    private static UserRow MapUser(Row r) => new(r.G("id"), r.S("email"), r.S("display_name"), r.S("password_hash"), r.SN("totp_secret"),
        r.SN("pending_totp_secret"), r.B("is_active"), r.B("is_platform_admin"), r.T("created_at"), r.TN("last_login_at"));

    public Task<UserRow?> FindUserByEmailAsync(string email, CancellationToken ct) =>
        SingleAsync($"SELECT {UserCols} FROM users WHERE lower(email) = lower(@e)", MapUser, ct, ("e", email));
    public Task<UserRow?> GetUserAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {UserCols} FROM users WHERE id = @id", MapUser, ct, ("id", id));
    public async Task<int> CountUsersAsync(CancellationToken ct) =>
        (await QueryAsync("SELECT count(*)::int AS n FROM users", r => r.I("n"), ct))[0];
    public Task InsertUserAsync(UserRow u, CancellationToken ct) => ExecAsync(
        $"INSERT INTO users ({UserCols}) VALUES (@id, @email, @name, @hash, @totp, @pending, @active, @admin, @created, @last)", ct,
        ("id", u.Id), ("email", u.Email), ("name", u.DisplayName), ("hash", u.PasswordHash), ("totp", u.TotpSecret), ("pending", u.PendingTotpSecret),
        ("active", u.IsActive), ("admin", u.IsPlatformAdmin), ("created", u.CreatedAt), ("last", u.LastLoginAt));
    public Task UpdateUserAsync(UserRow u, CancellationToken ct) => ExecAsync(
        "UPDATE users SET display_name = @name, password_hash = @hash, totp_secret = @totp, pending_totp_secret = @pending, is_active = @active, last_login_at = @last WHERE id = @id", ct,
        ("id", u.Id), ("name", u.DisplayName), ("hash", u.PasswordHash), ("totp", u.TotpSecret), ("pending", u.PendingTotpSecret), ("active", u.IsActive), ("last", u.LastLoginAt));

    // ───── Tenancy ─────
    private const string MerchantCols = "id, name, default_rate_policy::text AS default_rate_policy, by_direction_on_receive::text AS by_direction_on_receive, by_direction_on_pay::text AS by_direction_on_pay, default_statement_display_mode::text AS default_statement_display_mode, created_at, created_by";
    private static MerchantRow MapMerchant(Row r) => new(r.G("id"), r.S("name"), r.S("default_rate_policy"), r.S("by_direction_on_receive"),
        r.S("by_direction_on_pay"), r.S("default_statement_display_mode"), r.T("created_at"), r.G("created_by"));

    public Task<MerchantRow?> GetMerchantAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {MerchantCols} FROM merchants WHERE id = @id", MapMerchant, ct, ("id", id));
    public async Task<IReadOnlyList<MerchantRow>> ListMerchantsAsync(CancellationToken ct) =>
        await QueryAsync($"SELECT {MerchantCols} FROM merchants ORDER BY name", MapMerchant, ct);
    public Task InsertMerchantAsync(MerchantRow m, CancellationToken ct) => ExecAsync(
        "INSERT INTO merchants (id, name, default_rate_policy, by_direction_on_receive, by_direction_on_pay, default_statement_display_mode, created_at, created_by) VALUES (@id, @name, @p::rate_policy, @r::rate_side, @y::rate_side, @d::statement_display_mode, @c, @by)", ct,
        ("id", m.Id), ("name", m.Name), ("p", m.DefaultRatePolicy), ("r", m.ByDirectionOnReceive), ("y", m.ByDirectionOnPay), ("d", m.DefaultStatementDisplayMode),
        ("c", m.CreatedAt), ("by", m.CreatedBy));
    public Task UpdateMerchantAsync(MerchantRow m, CancellationToken ct) => ExecAsync(
        "UPDATE merchants SET name = @name, default_rate_policy = @p::rate_policy, by_direction_on_receive = @r::rate_side, by_direction_on_pay = @y::rate_side, default_statement_display_mode = @d::statement_display_mode WHERE id = @id", ct,
        ("id", m.Id), ("name", m.Name), ("p", m.DefaultRatePolicy), ("r", m.ByDirectionOnReceive), ("y", m.ByDirectionOnPay), ("d", m.DefaultStatementDisplayMode));

    // ───── Parties ─────
    private const string PartyCols = "id, merchant_id, display_name, is_customer, is_supplier, rate_policy::text AS rate_policy, statement_display_mode::text AS statement_display_mode, created_at";
    private static PartyRow MapParty(Row r) => new(r.G("id"), r.G("merchant_id"), r.S("display_name"), r.B("is_customer"), r.B("is_supplier"),
        r.SN("rate_policy"), r.SN("statement_display_mode"), r.T("created_at"));

    public Task<PartyRow?> GetPartyAsync(Guid merchantId, Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {PartyCols} FROM parties WHERE merchant_id = @m AND id = @id", MapParty, ct, ("m", merchantId), ("id", id));
    public async Task<IReadOnlyList<PartyRow>> ListPartiesAsync(Guid merchantId, CancellationToken ct) =>
        await QueryAsync($"SELECT {PartyCols} FROM parties WHERE merchant_id = @m ORDER BY display_name", MapParty, ct, ("m", merchantId));
    public async Task<IReadOnlyList<PartyAliasRow>> ListAliasesAsync(Guid merchantId, Guid? partyId, CancellationToken ct) =>
        await QueryAsync("SELECT id, merchant_id, party_id, alias, normalized_alias FROM party_aliases WHERE merchant_id = @m AND (@p::uuid IS NULL OR party_id = @p::uuid) ORDER BY id",
            r => new PartyAliasRow(r.G("id"), r.G("merchant_id"), r.G("party_id"), r.S("alias"), r.S("normalized_alias")), ct, ("m", merchantId), ("p", partyId));
    public async Task LockPartyAsync(Guid merchantId, Guid id, CancellationToken ct)
    {
        var found = await QueryAsync("SELECT 1 AS x FROM parties WHERE merchant_id = @m AND id = @id FOR UPDATE", r => r.I("x"), ct, ("m", merchantId), ("id", id));
        if (found.Count == 0) throw new NotFoundException("Party");
    }
    public Task InsertPartyAsync(PartyRow p, CancellationToken ct) => ExecAsync(
        "INSERT INTO parties (id, merchant_id, display_name, is_customer, is_supplier, rate_policy, statement_display_mode, created_at) VALUES (@id, @m, @name, @c, @s, @rp::rate_policy, @sd::statement_display_mode, @at)", ct,
        ("id", p.Id), ("m", p.MerchantId), ("name", p.DisplayName), ("c", p.IsCustomer), ("s", p.IsSupplier), ("rp", p.RatePolicy), ("sd", p.StatementDisplayMode), ("at", p.CreatedAt));
    public Task UpdatePartyAsync(PartyRow p, CancellationToken ct) => ExecAsync(
        "UPDATE parties SET display_name = @name, is_customer = @c, is_supplier = @s, rate_policy = @rp::rate_policy, statement_display_mode = @sd::statement_display_mode WHERE merchant_id = @m AND id = @id", ct,
        ("id", p.Id), ("m", p.MerchantId), ("name", p.DisplayName), ("c", p.IsCustomer), ("s", p.IsSupplier), ("rp", p.RatePolicy), ("sd", p.StatementDisplayMode));
    public async Task InsertMissingAliasesAsync(IEnumerable<PartyAliasRow> rows, CancellationToken ct)
    {
        foreach (var a in rows)
        {
            await ExecAsync("INSERT INTO party_aliases (id, merchant_id, party_id, alias, normalized_alias) SELECT @id, @m, @p, @a, @n WHERE NOT EXISTS (SELECT 1 FROM party_aliases WHERE merchant_id = @m AND party_id = @p AND normalized_alias = @n)", ct,
                ("id", a.Id), ("m", a.MerchantId), ("p", a.PartyId), ("a", a.Alias), ("n", a.NormalizedAlias));
        }
    }
    public async Task<IReadOnlyList<BalanceRow>> ListBalancesAsync(Guid merchantId, CancellationToken ct) =>
        await QueryAsync("SELECT party_id, currency::text AS currency, sum(CASE direction WHEN 'Debit' THEN amount ELSE -amount END) AS balance FROM account_transactions WHERE merchant_id = @m AND status <> 'Draft' GROUP BY party_id, currency",
            r => new BalanceRow(r.G("party_id"), r.S("currency"), r.D("balance")), ct, ("m", merchantId));

    // ───── Rates ─────
    private const string QuoteCols = "id, base_currency::text AS base_currency, quote_currency::text AS quote_currency, buy_rate, sell_rate, quoted_at, source, entered_by, entered_at, superseded_by";
    private static QuoteRow MapQuote(Row r) => new(r.G("id"), r.S("base_currency"), r.S("quote_currency"), r.D("buy_rate"), r.D("sell_rate"), r.T("quoted_at"),
        r.S("source"), r.G("entered_by"), r.T("entered_at"), r.GN("superseded_by"));

    public Task<QuoteRow?> GetQuoteAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {QuoteCols} FROM exchange_rate_quotes WHERE id = @id", MapQuote, ct, ("id", id));
    public async Task<IReadOnlyList<QuoteRow>> ListQuotesAsync(string? baseCurrency, string? quoteCurrency, bool activeOnly, int limit, CancellationToken ct) =>
        await QueryAsync($"SELECT {QuoteCols} FROM exchange_rate_quotes WHERE (@b::text IS NULL OR base_currency::text = @b::text) AND (@q::text IS NULL OR quote_currency::text = @q::text) AND (NOT @active OR superseded_by IS NULL) ORDER BY quoted_at DESC, entered_at DESC LIMIT @limit",
            MapQuote, ct, ("b", baseCurrency), ("q", quoteCurrency), ("active", activeOnly), ("limit", limit));
    public Task InsertQuoteAsync(QuoteRow q, CancellationToken ct) => ExecAsync(
        "INSERT INTO exchange_rate_quotes (id, base_currency, quote_currency, buy_rate, sell_rate, quoted_at, source, entered_by, entered_at, superseded_by) VALUES (@id, @b::currency_code, @q::currency_code, @buy, @sell, @at, @src, @by, @en, @sup)", ct,
        ("id", q.Id), ("b", q.BaseCurrency), ("q", q.QuoteCurrency), ("buy", q.BuyRate), ("sell", q.SellRate), ("at", q.QuotedAt), ("src", q.Source),
        ("by", q.EnteredBy), ("en", q.EnteredAt), ("sup", q.SupersededBy));
    public Task UpdateQuoteAsync(QuoteRow q, CancellationToken ct) =>
        ExecAsync("UPDATE exchange_rate_quotes SET superseded_by = @sup WHERE id = @id AND superseded_by IS DISTINCT FROM @sup::uuid", ct, ("id", q.Id), ("sup", q.SupersededBy));

    // ───── Ledger ─────
    private const string TxCols = "id, merchant_id, party_id, type::text AS type, direction::text AS direction, amount, currency::text AS currency, transaction_date, description, lines::text AS lines, status::text AS status, origin::text AS origin, source_extracted_entry_id, conversion_id, reversal_of_id, reversed_by_id, reversal_reason, recorded_at, recorded_by, posted_at, posted_by, idempotency_key";
    private static TransactionRow MapTx(Row r) => new(r.G("id"), r.G("merchant_id"), r.G("party_id"), r.S("type"), r.S("direction"), r.D("amount"),
        r.S("currency"), r.Date("transaction_date"), r.SN("description"), r.S("lines"), r.S("status"), r.S("origin"), r.GN("source_extracted_entry_id"),
        r.GN("conversion_id"), r.GN("reversal_of_id"), r.GN("reversed_by_id"), r.SN("reversal_reason"), r.T("recorded_at"), r.G("recorded_by"),
        r.TN("posted_at"), r.GN("posted_by"), r.S("idempotency_key"));

    public Task<TransactionRow?> GetTransactionAsync(Guid merchantId, Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {TxCols} FROM account_transactions WHERE merchant_id = @m AND id = @id", MapTx, ct, ("m", merchantId), ("id", id));
    public Task<TransactionRow?> FindTransactionByKeyAsync(Guid merchantId, string key, CancellationToken ct) =>
        SingleAsync($"SELECT {TxCols} FROM account_transactions WHERE merchant_id = @m AND idempotency_key = @k", MapTx, ct, ("m", merchantId), ("k", key));
    public async Task<IReadOnlyList<TransactionRow>> ListTransactionsByPartyAsync(Guid merchantId, Guid partyId, CancellationToken ct) =>
        await QueryAsync($"SELECT {TxCols} FROM account_transactions WHERE merchant_id = @m AND party_id = @p ORDER BY transaction_date, recorded_at, id", MapTx, ct, ("m", merchantId), ("p", partyId));
    public async Task<IReadOnlyList<TransactionRow>> ListTransactionsByConversionAsync(Guid merchantId, Guid conversionId, CancellationToken ct) =>
        await QueryAsync($"SELECT {TxCols} FROM account_transactions WHERE merchant_id = @m AND conversion_id = @c ORDER BY recorded_at, id", MapTx, ct, ("m", merchantId), ("c", conversionId));
    public async Task<IReadOnlyList<TransactionDocumentRow>> ListTransactionDocumentsAsync(IReadOnlyCollection<Guid> transactionIds, CancellationToken ct) =>
        await QueryAsync("SELECT transaction_id, document_id, merchant_id FROM transaction_documents WHERE transaction_id = ANY(@ids)",
            r => new TransactionDocumentRow(r.G("transaction_id"), r.G("document_id"), r.G("merchant_id")), ct, ("ids", transactionIds.ToArray()));
    public async Task<IReadOnlyList<Guid>> ListTransactionIdsOfDocumentAsync(Guid merchantId, Guid documentId, CancellationToken ct) =>
        await QueryAsync("SELECT transaction_id FROM transaction_documents WHERE merchant_id = @m AND document_id = @d ORDER BY transaction_id",
            r => r.G("transaction_id"), ct, ("m", merchantId), ("d", documentId));

    private static (string, object?)[] TxParams(TransactionRow t) =>
    [
        ("id", t.Id), ("m", t.MerchantId), ("p", t.PartyId), ("type", t.Type), ("dir", t.Direction), ("amount", t.Amount), ("cur", t.Currency),
        ("date", t.TransactionDate), ("desc", t.Description), ("lines", t.LinesJson), ("status", t.Status), ("origin", t.Origin),
        ("src", t.SourceExtractedEntryId), ("conv", t.ConversionId), ("revof", t.ReversalOfId), ("revby", t.ReversedById), ("reason", t.ReversalReason),
        ("rat", t.RecordedAt), ("rby", t.RecordedBy), ("pat", t.PostedAt), ("pby", t.PostedBy), ("key", t.IdempotencyKey),
    ];

    public Task InsertTransactionAsync(TransactionRow t, CancellationToken ct) => ExecAsync(
        """
        INSERT INTO account_transactions (id, merchant_id, party_id, type, direction, amount, currency, transaction_date, description, lines, status, origin,
            source_extracted_entry_id, conversion_id, reversal_of_id, reversed_by_id, reversal_reason, recorded_at, recorded_by, posted_at, posted_by, idempotency_key)
        VALUES (@id, @m, @p, @type::transaction_type, @dir::entry_direction, @amount, @cur::currency_code, @date, @desc,
            @lines::jsonb, @status::transaction_status, @origin::transaction_origin, @src, @conv, @revof, @revby, @reason,
            @rat, @rby, @pat, @pby, @key)
        """, ct, TxParams(t));

    public Task UpdateTransactionAsync(TransactionRow t, CancellationToken ct) => ExecAsync(
        """
        UPDATE account_transactions SET direction = @dir::entry_direction, amount = @amount, currency = @cur::currency_code, transaction_date = @date,
            description = @desc, lines = @lines::jsonb, status = @status::transaction_status, reversed_by_id = @revby, posted_at = @pat,
            posted_by = @pby
        WHERE merchant_id = @m AND id = @id
          AND (direction::text, amount, currency::text, transaction_date, description, lines, status::text, reversed_by_id, posted_at, posted_by)
              IS DISTINCT FROM (@dir::text, @amount::numeric, @cur::text, @date::date, @desc::text, @lines::jsonb, @status::text, @revby::uuid, @pat::timestamptz, @pby::uuid)
        """, ct, TxParams(t));

    public Task DeleteTransactionAsync(Guid merchantId, Guid id, CancellationToken ct) =>
        ExecAsync("DELETE FROM account_transactions WHERE merchant_id = @m AND id = @id", ct, ("m", merchantId), ("id", id));

    public async Task ReplaceTransactionDocumentsAsync(Guid merchantId, Guid transactionId, IReadOnlyCollection<Guid> documentIds, CancellationToken ct)
    {
        await ExecAsync("DELETE FROM transaction_documents WHERE transaction_id = @t AND NOT (document_id = ANY(@d))", ct,
            ("t", transactionId), ("d", documentIds.ToArray()));
        foreach (var documentId in documentIds)
        {
            await ExecAsync("INSERT INTO transaction_documents (transaction_id, document_id, merchant_id) VALUES (@t, @d, @m) ON CONFLICT DO NOTHING", ct,
                ("t", transactionId), ("d", documentId), ("m", merchantId));
        }
    }

    private const string ConvCols = "id, merchant_id, party_id, kind::text AS kind, source_amount, source_currency::text AS source_currency, target_amount, target_currency::text AS target_currency, rate_snapshot::text AS rate_snapshot, related_payment_id, description, conversion_date, status::text AS status, posted_at, posted_by, reversed_at, idempotency_key";
    private static ConversionRow MapConv(Row r) => new(r.G("id"), r.G("merchant_id"), r.G("party_id"), r.S("kind"), r.D("source_amount"), r.S("source_currency"),
        r.D("target_amount"), r.S("target_currency"), r.SN("rate_snapshot"), r.GN("related_payment_id"), r.S("description"), r.Date("conversion_date"),
        r.S("status"), r.TN("posted_at"), r.GN("posted_by"), r.TN("reversed_at"), r.S("idempotency_key"));

    public Task<ConversionRow?> GetConversionAsync(Guid merchantId, Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {ConvCols} FROM currency_conversions WHERE merchant_id = @m AND id = @id", MapConv, ct, ("m", merchantId), ("id", id));
    public Task<ConversionRow?> FindConversionByKeyAsync(Guid merchantId, string key, CancellationToken ct) =>
        SingleAsync($"SELECT {ConvCols} FROM currency_conversions WHERE merchant_id = @m AND idempotency_key = @k", MapConv, ct, ("m", merchantId), ("k", key));
    public async Task<IReadOnlyList<ConversionRow>> ListConversionsByPartyAsync(Guid merchantId, Guid partyId, CancellationToken ct) =>
        await QueryAsync($"SELECT {ConvCols} FROM currency_conversions WHERE merchant_id = @m AND party_id = @p ORDER BY conversion_date, id", MapConv, ct, ("m", merchantId), ("p", partyId));
    public Task InsertConversionAsync(ConversionRow c, CancellationToken ct) => ExecAsync(
        """
        INSERT INTO currency_conversions (id, merchant_id, party_id, kind, source_amount, source_currency, target_amount, target_currency, rate_snapshot,
            related_payment_id, description, conversion_date, status, posted_at, posted_by, reversed_at, idempotency_key)
        VALUES (@id, @m, @p, @kind::conversion_kind, @sa, @sc::currency_code, @ta, @tc::currency_code, @rate::jsonb,
            @pay, @desc, @date, @status::transaction_status, @pat, @pby, @rev, @key)
        """, ct,
        ("id", c.Id), ("m", c.MerchantId), ("p", c.PartyId), ("kind", c.Kind), ("sa", c.SourceAmount), ("sc", c.SourceCurrency), ("ta", c.TargetAmount),
        ("tc", c.TargetCurrency), ("rate", c.RateSnapshotJson), ("pay", c.RelatedPaymentId), ("desc", c.Description), ("date", c.ConversionDate),
        ("status", c.Status), ("pat", c.PostedAt), ("pby", c.PostedBy), ("rev", c.ReversedAt), ("key", c.IdempotencyKey));
    public Task UpdateConversionAsync(ConversionRow c, CancellationToken ct) => ExecAsync(
        "UPDATE currency_conversions SET status = @status::transaction_status, posted_at = @pat, posted_by = @pby, reversed_at = @rev WHERE merchant_id = @m AND id = @id AND (status::text, posted_at, posted_by, reversed_at) IS DISTINCT FROM (@status::text, @pat::timestamptz, @pby::uuid, @rev::timestamptz)", ct,
        ("id", c.Id), ("m", c.MerchantId), ("status", c.Status), ("pat", c.PostedAt), ("pby", c.PostedBy), ("rev", c.ReversedAt));

    // ───── Documents ─────
    private const string DocCols = "id, merchant_id, status::text AS status, duplicate_suspected, duplicate_of, storage_key, mime_type, size_bytes, sha256, original_file_name, category::text AS category, category_confidence, classified_by, document_date, received_at, source_channel, uploaded_by, closing_reason";
    private static DocumentRow MapDoc(Row r) => new(r.G("id"), r.GN("merchant_id"), r.S("status"), r.B("duplicate_suspected"), r.GN("duplicate_of"), r.S("storage_key"),
        r.S("mime_type"), r.L("size_bytes"), r.S("sha256"), r.S("original_file_name"), r.S("category"), r.DN("category_confidence"), r.S("classified_by"),
        r.DateN("document_date"), r.T("received_at"), r.S("source_channel"), r.G("uploaded_by"), r.SN("closing_reason"));

    public Task<DocumentRow?> GetDocumentAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {DocCols} FROM documents WHERE id = @id", MapDoc, ct, ("id", id));
    public async Task<IReadOnlyList<DocumentRow>> ListDocumentsAsync(string? status, Guid? merchantId, int limit, CancellationToken ct) =>
        await QueryAsync($"SELECT {DocCols} FROM documents WHERE (@s::text IS NULL OR status::text = @s::text) AND (@m::uuid IS NULL OR merchant_id = @m::uuid) ORDER BY received_at DESC LIMIT @limit",
            MapDoc, ct, ("s", status), ("m", merchantId), ("limit", limit));
    public async Task<IReadOnlyList<Guid>> FindDocumentsByHashAsync(string sha256, CancellationToken ct) =>
        await QueryAsync("SELECT id FROM documents WHERE sha256 = @h ORDER BY received_at", r => r.G("id"), ct, ("h", sha256));
    public Task InsertDocumentAsync(DocumentRow d, CancellationToken ct) => ExecAsync(
        """
        INSERT INTO documents (id, merchant_id, status, duplicate_suspected, duplicate_of, storage_key, mime_type, size_bytes, sha256, original_file_name, category,
            category_confidence, classified_by, document_date, received_at, source_channel, uploaded_by, closing_reason)
        VALUES (@id, @m, @status::document_status, @dup, @dupof, @key, @mime, @size, @sha, @name, @cat::document_category, @conf, @by,
            @date, @at, @channel, @up, @reason)
        """, ct,
        ("id", d.Id), ("m", d.MerchantId), ("status", d.Status), ("dup", d.DuplicateSuspected), ("dupof", d.DuplicateOf), ("key", d.StorageKey), ("mime", d.MimeType),
        ("size", d.SizeBytes), ("sha", d.Sha256), ("name", d.OriginalFileName), ("cat", d.Category), ("conf", d.CategoryConfidence), ("by", d.ClassifiedBy),
        ("date", d.DocumentDate), ("at", d.ReceivedAt), ("channel", d.SourceChannel), ("up", d.UploadedBy), ("reason", d.ClosingReason));
    public Task UpdateDocumentAsync(DocumentRow d, CancellationToken ct) => ExecAsync(
        """
        UPDATE documents SET merchant_id = @m, status = @status::document_status, duplicate_suspected = @dup, duplicate_of = @dupof,
            category = @cat::document_category, category_confidence = @conf, classified_by = @by, document_date = @date, closing_reason = @reason
        WHERE id = @id
        """, ct,
        ("id", d.Id), ("m", d.MerchantId), ("status", d.Status), ("dup", d.DuplicateSuspected), ("dupof", d.DuplicateOf), ("cat", d.Category),
        ("conf", d.CategoryConfidence), ("by", d.ClassifiedBy), ("date", d.DocumentDate), ("reason", d.ClosingReason));
    public async Task<IReadOnlyList<DocumentPageRow>> ListPagesAsync(Guid documentId, CancellationToken ct) =>
        await QueryAsync("SELECT id, merchant_id, document_id, page_number, width_px, height_px, rotation_deg FROM document_pages WHERE document_id = @d ORDER BY page_number",
            r => new DocumentPageRow(r.G("id"), r.G("merchant_id"), r.G("document_id"), r.I("page_number"), r.I("width_px"), r.I("height_px"), r.I("rotation_deg")),
            ct, ("d", documentId));
    public async Task<IReadOnlyList<DocumentAssetRow>> ListAssetsAsync(IReadOnlyCollection<Guid> pageIds, CancellationToken ct) =>
        await QueryAsync("SELECT id, merchant_id, page_id, kind, storage_key, created_at FROM document_assets WHERE page_id = ANY(@p) ORDER BY created_at",
            r => new DocumentAssetRow(r.G("id"), r.G("merchant_id"), r.G("page_id"), r.S("kind"), r.S("storage_key"), r.T("created_at")), ct, ("p", pageIds.ToArray()));
    public async Task InsertMissingPagesAsync(IEnumerable<DocumentPageRow> pages, IEnumerable<DocumentAssetRow> assets, CancellationToken ct)
    {
        foreach (var p in pages)
        {
            await ExecAsync("INSERT INTO document_pages (id, merchant_id, document_id, page_number, width_px, height_px, rotation_deg) VALUES (@id, @m, @d, @n, @w, @h, @r) ON CONFLICT (id) DO NOTHING", ct,
                ("id", p.Id), ("m", p.MerchantId), ("d", p.DocumentId), ("n", p.PageNumber), ("w", p.WidthPx), ("h", p.HeightPx), ("r", p.RotationDeg));
        }
        foreach (var a in assets)
        {
            await ExecAsync("INSERT INTO document_assets (id, merchant_id, page_id, kind, storage_key, created_at) SELECT @id, @m, @p, @k, @s, @at WHERE NOT EXISTS (SELECT 1 FROM document_assets WHERE page_id = @p AND kind = @k AND storage_key = @s)", ct,
                ("id", a.Id), ("m", a.MerchantId), ("p", a.PageId), ("k", a.Kind), ("s", a.StorageKey), ("at", a.CreatedAt));
        }
    }

    public Task InsertProcessingRunAsync(ProcessingRunRow r, CancellationToken ct) => ExecAsync(
        "INSERT INTO processing_runs (id, merchant_id, document_id, pipeline_version, ocr_provider, model, prompt_version, stages, started_at, completed_at, succeeded) VALUES (@id, @m, @d, @v, @ocr, @model, @prompt, @stages::jsonb, @s, @c, @ok)", ct,
        ("id", r.Id), ("m", r.MerchantId), ("d", r.DocumentId), ("v", r.PipelineVersion), ("ocr", r.OcrProvider), ("model", r.Model), ("prompt", r.PromptVersion),
        ("stages", r.StagesJson), ("s", r.StartedAt), ("c", r.CompletedAt), ("ok", r.Succeeded));
    public async Task<IReadOnlyList<ProcessingRunRow>> ListProcessingRunsAsync(Guid documentId, CancellationToken ct) =>
        await QueryAsync("SELECT id, merchant_id, document_id, pipeline_version, ocr_provider, model, prompt_version, stages::text AS stages, started_at, completed_at, succeeded FROM processing_runs WHERE document_id = @d ORDER BY started_at",
            r => new ProcessingRunRow(r.G("id"), r.G("merchant_id"), r.G("document_id"), r.S("pipeline_version"), r.SN("ocr_provider"), r.SN("model"),
                r.SN("prompt_version"), r.S("stages"), r.T("started_at"), r.TN("completed_at"), r.BN("succeeded")), ct, ("d", documentId));

    // ───── Extraction ─────
    public Task<ExtractionRecordRow?> GetCurrentExtractionAsync(Guid documentId, CancellationToken ct) =>
        SingleAsync("SELECT id, merchant_id, document_id, processing_run_id, version, is_current, created_at FROM extraction_records WHERE document_id = @d AND is_current",
            r => new ExtractionRecordRow(r.G("id"), r.G("merchant_id"), r.G("document_id"), r.G("processing_run_id"), r.I("version"), r.B("is_current"), r.T("created_at")),
            ct, ("d", documentId));
    public Task InsertExtractionAsync(ExtractionRecordRow x, CancellationToken ct) => ExecAsync(
        "INSERT INTO extraction_records (id, merchant_id, document_id, processing_run_id, version, is_current, created_at) VALUES (@id, @m, @d, @run, @v, @cur, @at)", ct,
        ("id", x.Id), ("m", x.MerchantId), ("d", x.DocumentId), ("run", x.ProcessingRunId), ("v", x.Version), ("cur", x.IsCurrent), ("at", x.CreatedAt));
    public Task UpdateExtractionAsync(ExtractionRecordRow x, CancellationToken ct) =>
        ExecAsync("UPDATE extraction_records SET is_current = @cur WHERE id = @id AND is_current IS DISTINCT FROM @cur", ct, ("id", x.Id), ("cur", x.IsCurrent));

    public async Task<IReadOnlyList<EntryRow>> ListEntriesAsync(Guid recordId, CancellationToken ct) =>
        await QueryAsync("SELECT id, merchant_id, extraction_record_id, party_name_raw, matched_party_id, match_candidates, written_balance, page_number, line_number, items::text AS items, resolution::text AS resolution, resolution_reason, posted_transaction_id, created_from_observation_id, created_manually_by FROM extracted_entries WHERE extraction_record_id = @r ORDER BY page_number, line_number NULLS LAST, id",
            r => new EntryRow(r.G("id"), r.G("merchant_id"), r.G("extraction_record_id"), r.SN("party_name_raw"), r.GN("matched_party_id"), r.GA("match_candidates"),
                r.DN("written_balance"), r.I("page_number"), r.IN("line_number"), r.S("items"), r.S("resolution"), r.SN("resolution_reason"),
                r.GN("posted_transaction_id"), r.GN("created_from_observation_id"), r.GN("created_manually_by")), ct, ("r", recordId));

    public async Task<IReadOnlyList<FieldRow>> ListFieldsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        await QueryAsync("SELECT id, merchant_id, extracted_entry_id, field_path, extracted_value, corrected_value, approved_value, bbox::text AS bbox, confidence, confidence_source, risk_level::text AS risk_level, is_confirmed, reviewed_by, reviewed_at FROM extracted_fields WHERE extracted_entry_id = ANY(@e) ORDER BY field_path",
            r => new FieldRow(r.G("id"), r.G("merchant_id"), r.G("extracted_entry_id"), r.S("field_path"), r.SN("extracted_value"), r.SN("corrected_value"),
                r.SN("approved_value"), r.SN("bbox"), r.DN("confidence"), r.SN("confidence_source"), r.S("risk_level"), r.B("is_confirmed"), r.GN("reviewed_by"),
                r.TN("reviewed_at")), ct, ("e", entryIds.ToArray()));

    public async Task<IReadOnlyList<ObservationRow>> ListObservationsAsync(Guid recordId, CancellationToken ct) =>
        await QueryAsync("SELECT id, merchant_id, extraction_record_id, text, probable_meaning, amount, currency::text AS currency, page_number FROM observations WHERE extraction_record_id = @r ORDER BY id",
            r => new ObservationRow(r.G("id"), r.G("merchant_id"), r.G("extraction_record_id"), r.S("text"), r.SN("probable_meaning"), r.DN("amount"),
                r.SN("currency"), r.I("page_number")), ct, ("r", recordId));

    public Task UpsertEntryAsync(EntryRow e, CancellationToken ct) => ExecAsync(
        """
        INSERT INTO extracted_entries (id, merchant_id, extraction_record_id, party_name_raw, matched_party_id, match_candidates, written_balance, page_number,
            line_number, items, resolution, resolution_reason, posted_transaction_id, created_from_observation_id, created_manually_by)
        VALUES (@id, @m, @r, @raw, @party, @cand, @wb, @page, @line, @items::jsonb, @res::entry_resolution, @reason,
            @tx, @obs, @manual)
        ON CONFLICT (id) DO UPDATE SET matched_party_id = EXCLUDED.matched_party_id, match_candidates = EXCLUDED.match_candidates,
            resolution = EXCLUDED.resolution, resolution_reason = EXCLUDED.resolution_reason, posted_transaction_id = EXCLUDED.posted_transaction_id
        WHERE (extracted_entries.matched_party_id, extracted_entries.match_candidates, extracted_entries.resolution, extracted_entries.resolution_reason,
               extracted_entries.posted_transaction_id)
              IS DISTINCT FROM (EXCLUDED.matched_party_id, EXCLUDED.match_candidates, EXCLUDED.resolution, EXCLUDED.resolution_reason, EXCLUDED.posted_transaction_id)
        """, ct,
        ("id", e.Id), ("m", e.MerchantId), ("r", e.ExtractionRecordId), ("raw", e.PartyNameRaw), ("party", e.MatchedPartyId), ("cand", e.MatchCandidates),
        ("wb", e.WrittenBalance), ("page", e.PageNumber), ("line", e.LineNumber), ("items", e.ItemsJson), ("res", e.Resolution), ("reason", e.ResolutionReason),
        ("tx", e.PostedTransactionId), ("obs", e.CreatedFromObservationId), ("manual", e.CreatedManuallyBy));

    public Task UpsertFieldAsync(FieldRow f, CancellationToken ct) => ExecAsync(
        """
        INSERT INTO extracted_fields (id, merchant_id, extracted_entry_id, field_path, extracted_value, corrected_value, approved_value, bbox, confidence,
            confidence_source, risk_level, is_confirmed, reviewed_by, reviewed_at)
        VALUES (@id, @m, @e, @path, @ev, @cv, @av, @bbox::jsonb, @conf, @src, @risk::risk_level, @ok, @by, @at)
        ON CONFLICT (extracted_entry_id, field_path) DO UPDATE SET corrected_value = EXCLUDED.corrected_value, approved_value = EXCLUDED.approved_value,
            is_confirmed = EXCLUDED.is_confirmed, reviewed_by = EXCLUDED.reviewed_by, reviewed_at = EXCLUDED.reviewed_at
        WHERE (extracted_fields.corrected_value, extracted_fields.approved_value, extracted_fields.is_confirmed, extracted_fields.reviewed_by, extracted_fields.reviewed_at)
              IS DISTINCT FROM (EXCLUDED.corrected_value, EXCLUDED.approved_value, EXCLUDED.is_confirmed, EXCLUDED.reviewed_by, EXCLUDED.reviewed_at)
        """, ct,
        ("id", f.Id), ("m", f.MerchantId), ("e", f.ExtractedEntryId), ("path", f.FieldPath), ("ev", f.ExtractedValue), ("cv", f.CorrectedValue),
        ("av", f.ApprovedValue), ("bbox", f.BboxJson), ("conf", f.Confidence), ("src", f.ConfidenceSource), ("risk", f.RiskLevel), ("ok", f.IsConfirmed),
        ("by", f.ReviewedBy), ("at", f.ReviewedAt));

    public Task InsertObservationAsync(ObservationRow o, CancellationToken ct) => ExecAsync(
        "INSERT INTO observations (id, merchant_id, extraction_record_id, text, probable_meaning, amount, currency, page_number) VALUES (@id, @m, @r, @t, @pm, @a, @c::currency_code, @p)", ct,
        ("id", o.Id), ("m", o.MerchantId), ("r", o.ExtractionRecordId), ("t", o.Text), ("pm", o.ProbableMeaning), ("a", o.Amount), ("c", o.Currency), ("p", o.PageNumber));

    // ───── Statements ─────
    private const string StmtCols = "id, merchant_id, party_id, period_from, period_to, display_mode::text AS display_mode, consolidation_currency::text AS consolidation_currency, snapshot::text AS snapshot, last_transaction_id_included, included_transaction_count, pdf_storage_key, xlsx_storage_key, status::text AS status, generated_at, generated_by, delivered_at";
    private static StatementRow MapStmt(Row r) => new(r.G("id"), r.G("merchant_id"), r.G("party_id"), r.Date("period_from"), r.Date("period_to"), r.S("display_mode"),
        r.SN("consolidation_currency"), r.S("snapshot"), r.GN("last_transaction_id_included"), r.I("included_transaction_count"), r.SN("pdf_storage_key"),
        r.SN("xlsx_storage_key"), r.S("status"), r.T("generated_at"), r.G("generated_by"), r.TN("delivered_at"));

    public Task<StatementRow?> GetStatementAsync(Guid merchantId, Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {StmtCols} FROM generated_statements WHERE merchant_id = @m AND id = @id", MapStmt, ct, ("m", merchantId), ("id", id));
    public async Task<IReadOnlyList<StatementRow>> ListStatementsAsync(Guid merchantId, Guid partyId, CancellationToken ct) =>
        await QueryAsync($"SELECT {StmtCols} FROM generated_statements WHERE merchant_id = @m AND party_id = @p ORDER BY generated_at DESC", MapStmt, ct, ("m", merchantId), ("p", partyId));
    public Task InsertStatementAsync(StatementRow s, CancellationToken ct) => ExecAsync(
        """
        INSERT INTO generated_statements (id, merchant_id, party_id, period_from, period_to, display_mode, consolidation_currency, snapshot,
            last_transaction_id_included, included_transaction_count, pdf_storage_key, xlsx_storage_key, status, generated_at, generated_by, delivered_at)
        VALUES (@id, @m, @p, @f, @t, @mode::statement_display_mode, @cc::currency_code, @snap::jsonb, @last, @n, @pdf, @xlsx,
            @status::statement_status, @at, @by, @del)
        """, ct,
        ("id", s.Id), ("m", s.MerchantId), ("p", s.PartyId), ("f", s.PeriodFrom), ("t", s.PeriodTo), ("mode", s.DisplayMode), ("cc", s.ConsolidationCurrency),
        ("snap", s.SnapshotJson), ("last", s.LastTransactionIdIncluded), ("n", s.IncludedTransactionCount), ("pdf", s.PdfStorageKey), ("xlsx", s.XlsxStorageKey),
        ("status", s.Status), ("at", s.GeneratedAt), ("by", s.GeneratedBy), ("del", s.DeliveredAt));
    public Task UpdateStatementAsync(StatementRow s, CancellationToken ct) => ExecAsync(
        "UPDATE generated_statements SET status = @status::statement_status, pdf_storage_key = @pdf, xlsx_storage_key = @xlsx, delivered_at = @del WHERE merchant_id = @m AND id = @id AND (status::text, pdf_storage_key, xlsx_storage_key, delivered_at) IS DISTINCT FROM (@status::text, @pdf::text, @xlsx::text, @del::timestamptz)", ct,
        ("id", s.Id), ("m", s.MerchantId), ("status", s.Status), ("pdf", s.PdfStorageKey), ("xlsx", s.XlsxStorageKey), ("del", s.DeliveredAt));

    // ───── Events ─────
    public Task InsertEventAsync(EventRow e, CancellationToken ct) => ExecAsync(
        "INSERT INTO domain_events (id, merchant_id, event_type, aggregate_id, payload, occurred_at, actor) VALUES (@id, @m, @type, @agg, @payload::jsonb, @at, @actor)", ct,
        ("id", e.Id), ("m", e.MerchantId), ("type", e.EventType), ("agg", e.AggregateId), ("payload", e.Payload), ("at", e.OccurredAt), ("actor", e.Actor));
    public async Task<IReadOnlyList<EventRow>> ListEventsAsync(Guid? merchantId, Guid? aggregateId, int limit, CancellationToken ct) =>
        await QueryAsync("SELECT id, merchant_id, event_type, aggregate_id, payload::text AS payload, occurred_at, actor FROM domain_events WHERE (@m::uuid IS NULL OR merchant_id = @m::uuid) AND (@a::uuid IS NULL OR aggregate_id = @a::uuid) ORDER BY occurred_at DESC, id DESC LIMIT @limit",
            r => new EventRow(r.G("id"), r.GN("merchant_id"), r.S("event_type"), r.G("aggregate_id"), r.S("payload"), r.T("occurred_at"), r.GN("actor")), ct,
            ("m", merchantId), ("a", aggregateId), ("limit", limit));
}
