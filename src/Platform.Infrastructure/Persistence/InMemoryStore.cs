using Platform.Application;
using Platform.Domain.SharedKernel;

namespace Platform.Infrastructure.Persistence;

/// <summary>
/// A store in process memory for tests and the local demo mode (data is lost on exit). One session at a time; a session works on a
/// copy of the tables and replaces them on commit, so a failed use case leaves nothing behind, like a database rollback.
/// It mirrors the database's unique constraints that act as the last line of defence (ADR-003).
/// </summary>
public sealed class InMemoryStore : IPlatformStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Tables _committed = new();

    public async Task<IStoreSession> BeginAsync(UserId? actor, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        return new StoreSession(new Session(this, _committed.Copy()), actor);
    }

    internal sealed class Tables
    {
        public Dictionary<Guid, UserRow> Users { get; init; } = [];
        public Dictionary<Guid, MerchantRow> Merchants { get; init; } = [];
        public Dictionary<Guid, PartyRow> Parties { get; init; } = [];
        public List<PartyAliasRow> Aliases { get; init; } = [];
        public Dictionary<Guid, QuoteRow> Quotes { get; init; } = [];
        public Dictionary<Guid, TransactionRow> Transactions { get; init; } = [];
        public List<TransactionDocumentRow> TransactionDocuments { get; init; } = [];
        public Dictionary<Guid, ConversionRow> Conversions { get; init; } = [];
        public Dictionary<Guid, DocumentRow> Documents { get; init; } = [];
        public Dictionary<Guid, DocumentPageRow> Pages { get; init; } = [];
        public List<DocumentAssetRow> Assets { get; init; } = [];
        public Dictionary<Guid, ProcessingRunRow> Runs { get; init; } = [];
        public Dictionary<Guid, ExtractionRecordRow> Extractions { get; init; } = [];
        public Dictionary<Guid, EntryRow> Entries { get; init; } = [];
        public Dictionary<(Guid Entry, string Path), FieldRow> Fields { get; init; } = [];
        public Dictionary<Guid, ObservationRow> Observations { get; init; } = [];
        public Dictionary<Guid, StatementRow> Statements { get; init; } = [];
        public List<EventRow> Events { get; init; } = [];

        // Rows are immutable records, so copying the collections is a full snapshot.
        public Tables Copy() => new()
        {
            Users = new(Users), Merchants = new(Merchants), Parties = new(Parties), Aliases = [.. Aliases], Quotes = new(Quotes),
            Transactions = new(Transactions), TransactionDocuments = [.. TransactionDocuments], Conversions = new(Conversions),
            Documents = new(Documents), Pages = new(Pages), Assets = [.. Assets], Runs = new(Runs), Extractions = new(Extractions),
            Entries = new(Entries), Fields = new(Fields), Observations = new(Observations), Statements = new(Statements), Events = [.. Events],
        };
    }

    private sealed class Session(InMemoryStore store, Tables t) : IRowSession
    {
        private bool _released;

        public Task CommitAsync(CancellationToken ct)
        {
            CheckUniques();
            store._committed = t.Copy();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (!_released)
            {
                _released = true;
                store._gate.Release();
            }
            return ValueTask.CompletedTask;
        }

        private static Exception Conflict(string code, string message) => new DomainException(new DomainError(code, message));

        /// <summary>The database's unique indexes that guard L04, L07, L08, L09 and one settlement per payment.</summary>
        private void CheckUniques()
        {
            if (t.Transactions.Values.GroupBy(x => (x.MerchantId, x.IdempotencyKey)).Any(g => g.Count() > 1)
                || t.Conversions.Values.GroupBy(x => (x.MerchantId, x.IdempotencyKey)).Any(g => g.Count() > 1))
                throw Conflict("L08.DuplicateKey", "This idempotency key was already used.");
            if (t.Transactions.Values.Where(x => x.SourceExtractedEntryId is not null).GroupBy(x => x.SourceExtractedEntryId).Any(g => g.Count() > 1))
                throw Conflict("L07.DuplicateSource", "This extracted entry was already posted.");
            if (t.Transactions.Values.Where(x => x.ReversalOfId is not null).GroupBy(x => x.ReversalOfId).Any(g => g.Count() > 1))
                throw Conflict("L04.AlreadyReversed", "This transaction was already reversed.");
            if (t.Transactions.Values.Where(x => x is { Type: "OpeningBalance", Status: "Posted" }).GroupBy(x => (x.MerchantId, x.PartyId, x.Currency)).Any(g => g.Count() > 1))
                throw Conflict("L09.DuplicateOpeningBalance", "This party already has an opening balance in this currency.");
            if (t.Conversions.Values.Where(x => x is { RelatedPaymentId: not null, Status: "Posted" }).GroupBy(x => x.RelatedPaymentId).Any(g => g.Count() > 1))
                throw Conflict("CONV.PaymentAlreadySettled", "This payment is already settled by another conversion.");
            if (t.Extractions.Values.Where(x => x.IsCurrent).GroupBy(x => x.DocumentId).Any(g => g.Count() > 1))
                throw Conflict("EXT.TwoCurrentVersions", "A document has one current extraction.");
        }

        // ───── Identity ─────
        public Task<UserRow?> FindUserByEmailAsync(string email, CancellationToken ct) =>
            Task.FromResult(t.Users.Values.FirstOrDefault(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase)));
        public Task<UserRow?> GetUserAsync(Guid id, CancellationToken ct) => Task.FromResult(t.Users.GetValueOrDefault(id));
        public Task<int> CountUsersAsync(CancellationToken ct) => Task.FromResult(t.Users.Count);
        public Task InsertUserAsync(UserRow row, CancellationToken ct)
        {
            if (t.Users.Values.Any(u => string.Equals(u.Email, row.Email, StringComparison.OrdinalIgnoreCase)))
                throw Conflict("AUTH.EmailTaken", "This email is already registered.");
            t.Users.Add(row.Id, row);
            return Task.CompletedTask;
        }
        public Task UpdateUserAsync(UserRow row, CancellationToken ct) { t.Users[row.Id] = row; return Task.CompletedTask; }

        // ───── Tenancy ─────
        public Task<MerchantRow?> GetMerchantAsync(Guid id, CancellationToken ct) => Task.FromResult(t.Merchants.GetValueOrDefault(id));
        public Task<IReadOnlyList<MerchantRow>> ListMerchantsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<MerchantRow>>([.. t.Merchants.Values]);
        public Task InsertMerchantAsync(MerchantRow row, CancellationToken ct) { t.Merchants.Add(row.Id, row); return Task.CompletedTask; }
        public Task UpdateMerchantAsync(MerchantRow row, CancellationToken ct) { t.Merchants[row.Id] = row; return Task.CompletedTask; }

        // ───── Parties ─────
        public Task<PartyRow?> GetPartyAsync(Guid merchantId, Guid id, CancellationToken ct) =>
            Task.FromResult(t.Parties.GetValueOrDefault(id) is { } p && p.MerchantId == merchantId ? p : null);
        public Task<IReadOnlyList<PartyRow>> ListPartiesAsync(Guid merchantId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PartyRow>>([.. t.Parties.Values.Where(p => p.MerchantId == merchantId)]);
        public Task<IReadOnlyList<PartyAliasRow>> ListAliasesAsync(Guid merchantId, Guid? partyId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PartyAliasRow>>([.. t.Aliases.Where(a => a.MerchantId == merchantId && (partyId is null || a.PartyId == partyId))]);
        public Task LockPartyAsync(Guid merchantId, Guid id, CancellationToken ct) =>
            t.Parties.GetValueOrDefault(id) is { } p && p.MerchantId == merchantId ? Task.CompletedTask : throw new NotFoundException("Party");
        public Task InsertPartyAsync(PartyRow row, CancellationToken ct)
        {
            if (!t.Merchants.ContainsKey(row.MerchantId)) throw Conflict("L01.CrossReference", "Unknown merchant.");
            t.Parties.Add(row.Id, row);
            return Task.CompletedTask;
        }
        public Task UpdatePartyAsync(PartyRow row, CancellationToken ct) { t.Parties[row.Id] = row; return Task.CompletedTask; }
        public Task InsertMissingAliasesAsync(IEnumerable<PartyAliasRow> rows, CancellationToken ct)
        {
            foreach (var a in rows)
                if (!t.Aliases.Any(x => x.MerchantId == a.MerchantId && x.PartyId == a.PartyId && x.NormalizedAlias == a.NormalizedAlias)) t.Aliases.Add(a);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<BalanceRow>> ListBalancesAsync(Guid merchantId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BalanceRow>>([.. t.Transactions.Values
                .Where(x => x.MerchantId == merchantId && x.Status != "Draft")
                .GroupBy(x => (x.PartyId, x.Currency))
                .Select(g => new BalanceRow(g.Key.PartyId, g.Key.Currency, g.Sum(x => x.Direction == "Debit" ? x.Amount : -x.Amount)))]);

        // ───── Rates ─────
        public Task<QuoteRow?> GetQuoteAsync(Guid id, CancellationToken ct) => Task.FromResult(t.Quotes.GetValueOrDefault(id));
        public Task<IReadOnlyList<QuoteRow>> ListQuotesAsync(string? baseCurrency, string? quoteCurrency, bool activeOnly, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<QuoteRow>>([.. t.Quotes.Values
                .Where(q => (baseCurrency is null || q.BaseCurrency == baseCurrency) && (quoteCurrency is null || q.QuoteCurrency == quoteCurrency)
                            && (!activeOnly || q.SupersededBy is null))
                .OrderByDescending(q => q.QuotedAt).ThenByDescending(q => q.EnteredAt).Take(limit)]);
        public Task InsertQuoteAsync(QuoteRow row, CancellationToken ct) { t.Quotes.Add(row.Id, row); return Task.CompletedTask; }
        public Task UpdateQuoteAsync(QuoteRow row, CancellationToken ct) { t.Quotes[row.Id] = row; return Task.CompletedTask; }

        // ───── Ledger ─────
        public Task<TransactionRow?> GetTransactionAsync(Guid merchantId, Guid id, CancellationToken ct) =>
            Task.FromResult(t.Transactions.GetValueOrDefault(id) is { } x && x.MerchantId == merchantId ? x : null);
        public Task<TransactionRow?> FindTransactionByKeyAsync(Guid merchantId, string key, CancellationToken ct) =>
            Task.FromResult(t.Transactions.Values.FirstOrDefault(x => x.MerchantId == merchantId && x.IdempotencyKey == key));
        public Task<IReadOnlyList<TransactionRow>> ListTransactionsByPartyAsync(Guid merchantId, Guid partyId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TransactionRow>>([.. t.Transactions.Values.Where(x => x.MerchantId == merchantId && x.PartyId == partyId)]);
        public Task<IReadOnlyList<TransactionRow>> ListTransactionsByConversionAsync(Guid merchantId, Guid conversionId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TransactionRow>>([.. t.Transactions.Values.Where(x => x.MerchantId == merchantId && x.ConversionId == conversionId)]);
        public Task<IReadOnlyList<TransactionDocumentRow>> ListTransactionDocumentsAsync(IReadOnlyCollection<Guid> transactionIds, CancellationToken ct)
        {
            var ids = transactionIds.ToHashSet();
            return Task.FromResult<IReadOnlyList<TransactionDocumentRow>>([.. t.TransactionDocuments.Where(d => ids.Contains(d.TransactionId))]);
        }
        public Task<IReadOnlyList<Guid>> ListTransactionIdsOfDocumentAsync(Guid merchantId, Guid documentId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Guid>>([.. t.TransactionDocuments.Where(d => d.MerchantId == merchantId && d.DocumentId == documentId).Select(d => d.TransactionId)]);
        public Task InsertTransactionAsync(TransactionRow row, CancellationToken ct)
        {
            if (!t.Parties.TryGetValue(row.PartyId, out var p) || p.MerchantId != row.MerchantId) throw Conflict("L01.CrossReference", "Unknown party.");
            t.Transactions.Add(row.Id, row);
            return Task.CompletedTask;
        }
        public Task UpdateTransactionAsync(TransactionRow row, CancellationToken ct)
        {
            if (t.Transactions.TryGetValue(row.Id, out var old) && old.Status != "Draft"
                && old with { Status = row.Status, ReversedById = row.ReversedById } != row)
                throw Conflict("L03.PostedIsImmutable", "A posted transaction cannot be changed.");
            t.Transactions[row.Id] = row;
            return Task.CompletedTask;
        }
        public Task DeleteTransactionAsync(Guid merchantId, Guid id, CancellationToken ct)
        {
            if (t.Transactions.TryGetValue(id, out var old) && old.Status != "Draft") throw Conflict("L03.PostedIsImmutable", "A posted transaction cannot be deleted.");
            t.Transactions.Remove(id);
            return Task.CompletedTask;
        }
        public Task ReplaceTransactionDocumentsAsync(Guid merchantId, Guid transactionId, IReadOnlyCollection<Guid> documentIds, CancellationToken ct)
        {
            foreach (var documentId in documentIds)
                if (!t.Documents.TryGetValue(documentId, out var d) || d.MerchantId != merchantId) throw Conflict("L01.CrossReference", "Document of another merchant.");
            t.TransactionDocuments.RemoveAll(d => d.TransactionId == transactionId);
            t.TransactionDocuments.AddRange(documentIds.Select(d => new TransactionDocumentRow(transactionId, d, merchantId)));
            return Task.CompletedTask;
        }

        public Task<ConversionRow?> GetConversionAsync(Guid merchantId, Guid id, CancellationToken ct) =>
            Task.FromResult(t.Conversions.GetValueOrDefault(id) is { } c && c.MerchantId == merchantId ? c : null);
        public Task<ConversionRow?> FindConversionByKeyAsync(Guid merchantId, string key, CancellationToken ct) =>
            Task.FromResult(t.Conversions.Values.FirstOrDefault(c => c.MerchantId == merchantId && c.IdempotencyKey == key));
        public Task<IReadOnlyList<ConversionRow>> ListConversionsByPartyAsync(Guid merchantId, Guid partyId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ConversionRow>>([.. t.Conversions.Values.Where(c => c.MerchantId == merchantId && c.PartyId == partyId)]);
        public Task InsertConversionAsync(ConversionRow row, CancellationToken ct) { t.Conversions.Add(row.Id, row); return Task.CompletedTask; }
        public Task UpdateConversionAsync(ConversionRow row, CancellationToken ct) { t.Conversions[row.Id] = row; return Task.CompletedTask; }

        // ───── Documents ─────
        public Task<DocumentRow?> GetDocumentAsync(Guid id, CancellationToken ct) => Task.FromResult(t.Documents.GetValueOrDefault(id));
        public Task<IReadOnlyList<DocumentRow>> ListDocumentsAsync(string? status, Guid? merchantId, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DocumentRow>>([.. t.Documents.Values
                .Where(d => (status is null || d.Status == status) && (merchantId is null || d.MerchantId == merchantId))
                .OrderByDescending(d => d.ReceivedAt).Take(limit)]);
        public Task<IReadOnlyList<Guid>> FindDocumentsByHashAsync(string sha256, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Guid>>([.. t.Documents.Values.Where(d => d.Sha256 == sha256).OrderBy(d => d.ReceivedAt).Select(d => d.Id)]);
        public Task InsertDocumentAsync(DocumentRow row, CancellationToken ct) { t.Documents.Add(row.Id, row); return Task.CompletedTask; }
        public Task UpdateDocumentAsync(DocumentRow row, CancellationToken ct)
        {
            var old = t.Documents[row.Id];
            if ((old.StorageKey, old.Sha256, old.SizeBytes, old.MimeType, old.OriginalFileName) != (row.StorageKey, row.Sha256, row.SizeBytes, row.MimeType, row.OriginalFileName))
                throw Conflict("X01.OriginalFileImmutable", "The original file never changes.");
            t.Documents[row.Id] = row;
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<DocumentPageRow>> ListPagesAsync(Guid documentId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DocumentPageRow>>([.. t.Pages.Values.Where(p => p.DocumentId == documentId).OrderBy(p => p.PageNumber)]);
        public Task<IReadOnlyList<DocumentAssetRow>> ListAssetsAsync(IReadOnlyCollection<Guid> pageIds, CancellationToken ct)
        {
            var ids = pageIds.ToHashSet();
            return Task.FromResult<IReadOnlyList<DocumentAssetRow>>([.. t.Assets.Where(a => ids.Contains(a.PageId))]);
        }
        public Task InsertMissingPagesAsync(IEnumerable<DocumentPageRow> pages, IEnumerable<DocumentAssetRow> assets, CancellationToken ct)
        {
            foreach (var p in pages) t.Pages.TryAdd(p.Id, p);
            foreach (var a in assets)
                if (!t.Assets.Any(x => x.PageId == a.PageId && x.Kind == a.Kind && x.StorageKey == a.StorageKey)) t.Assets.Add(a);
            return Task.CompletedTask;
        }

        public Task InsertProcessingRunAsync(ProcessingRunRow row, CancellationToken ct) { t.Runs.Add(row.Id, row); return Task.CompletedTask; }
        public Task<IReadOnlyList<ProcessingRunRow>> ListProcessingRunsAsync(Guid documentId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProcessingRunRow>>([.. t.Runs.Values.Where(r => r.DocumentId == documentId).OrderBy(r => r.StartedAt)]);

        public Task<ExtractionRecordRow?> GetCurrentExtractionAsync(Guid documentId, CancellationToken ct) =>
            Task.FromResult(t.Extractions.Values.FirstOrDefault(x => x.DocumentId == documentId && x.IsCurrent));
        public Task InsertExtractionAsync(ExtractionRecordRow row, CancellationToken ct)
        {
            if (row.IsCurrent && t.Extractions.Values.Any(x => x.DocumentId == row.DocumentId && x.IsCurrent))
                throw Conflict("EXT.TwoCurrentVersions", "Clear the current version first.");
            t.Extractions.Add(row.Id, row);
            return Task.CompletedTask;
        }
        public Task UpdateExtractionAsync(ExtractionRecordRow row, CancellationToken ct) { t.Extractions[row.Id] = row; return Task.CompletedTask; }
        public Task<IReadOnlyList<EntryRow>> ListEntriesAsync(Guid recordId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<EntryRow>>([.. t.Entries.Values.Where(e => e.ExtractionRecordId == recordId)
                .OrderBy(e => e.PageNumber).ThenBy(e => e.LineNumber ?? int.MaxValue).ThenBy(e => e.Id)]);
        public Task<IReadOnlyList<FieldRow>> ListFieldsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct)
        {
            var ids = entryIds.ToHashSet();
            return Task.FromResult<IReadOnlyList<FieldRow>>([.. t.Fields.Values.Where(f => ids.Contains(f.ExtractedEntryId))]);
        }
        public Task<IReadOnlyList<ObservationRow>> ListObservationsAsync(Guid recordId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ObservationRow>>([.. t.Observations.Values.Where(o => o.ExtractionRecordId == recordId).OrderBy(o => o.Id)]);
        public Task UpsertEntryAsync(EntryRow row, CancellationToken ct)
        {
            if (t.Entries.TryGetValue(row.Id, out var old) && old.Resolution != "Pending"
                && !EntryEquals(old with { PostedTransactionId = row.PostedTransactionId }, row))
                throw Conflict("ENTRY.Resolved", "This entry is already resolved.");
            t.Entries[row.Id] = row;
            return Task.CompletedTask;
        }
        private static bool EntryEquals(EntryRow a, EntryRow b) =>
            a with { MatchCandidates = [] } == b with { MatchCandidates = [] } && a.MatchCandidates.SequenceEqual(b.MatchCandidates);
        public Task UpsertFieldAsync(FieldRow row, CancellationToken ct)
        {
            var key = (row.ExtractedEntryId, row.FieldPath);
            if (t.Fields.TryGetValue(key, out var old))
            {
                if (old.ExtractedValue != row.ExtractedValue) throw Conflict("X03.ExtractedValueImmutable", "The extracted value is never overwritten.");
                if (old.ApprovedValue is not null && old.ApprovedValue != row.ApprovedValue) throw Conflict("X03.ApprovedValueImmutable", "Approved values are final.");
                t.Fields[key] = row with { Id = old.Id };
            }
            else t.Fields[key] = row;
            return Task.CompletedTask;
        }
        public Task InsertObservationAsync(ObservationRow row, CancellationToken ct) { t.Observations.Add(row.Id, row); return Task.CompletedTask; }

        // ───── Statements ─────
        public Task<StatementRow?> GetStatementAsync(Guid merchantId, Guid id, CancellationToken ct) =>
            Task.FromResult(t.Statements.GetValueOrDefault(id) is { } s && s.MerchantId == merchantId ? s : null);
        public Task<IReadOnlyList<StatementRow>> ListStatementsAsync(Guid merchantId, Guid partyId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StatementRow>>([.. t.Statements.Values.Where(s => s.MerchantId == merchantId && s.PartyId == partyId)]);
        public Task InsertStatementAsync(StatementRow row, CancellationToken ct) { t.Statements.Add(row.Id, row); return Task.CompletedTask; }
        public Task UpdateStatementAsync(StatementRow row, CancellationToken ct)
        {
            var old = t.Statements[row.Id];
            if (old with { Status = row.Status, PdfStorageKey = row.PdfStorageKey, XlsxStorageKey = row.XlsxStorageKey, DeliveredAt = row.DeliveredAt } != row)
                throw Conflict("STMT.Immutable", $"A generated statement does not change. {Diff(old, row)}");
            t.Statements[row.Id] = row;
            return Task.CompletedTask;
        }

        private static string Diff<T>(T a, T b) where T : notnull =>
            string.Join("; ", typeof(T).GetProperties().Where(p => !Equals(p.GetValue(a), p.GetValue(b)))
                .Select(p => $"{p.Name}: '{p.GetValue(a)}' → '{p.GetValue(b)}'"));

        // ───── Events ─────
        public Task InsertEventAsync(EventRow row, CancellationToken ct) { t.Events.Add(row); return Task.CompletedTask; }
        public Task<IReadOnlyList<EventRow>> ListEventsAsync(Guid? merchantId, Guid? aggregateId, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<EventRow>>([.. t.Events
                .Where(e => (merchantId is null || e.MerchantId == merchantId) && (aggregateId is null || e.AggregateId == aggregateId))
                .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id).Take(limit)]);
    }
}
