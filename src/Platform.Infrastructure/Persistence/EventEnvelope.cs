using Platform.Domain.Currency;
using Platform.Domain.Documents;
using Platform.Domain.Extraction;
using Platform.Domain.Ledger;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;
using Platform.Domain.Statements;
using Platform.Domain.Tenancy;

namespace Platform.Infrastructure.Persistence;

/// <summary>Turns a domain event into an outbox/audit row: which merchant it concerns and which aggregate it is about.</summary>
internal static class EventEnvelope
{
    public static EventRow ToRow(IDomainEvent e, Guid? contextMerchant, Guid? actor)
    {
        var (aggregate, merchant) = e switch
        {
            MerchantCreated x => (x.MerchantId.Value, (Guid?)x.MerchantId.Value),
            PartyCreated x => (x.PartyId.Value, x.MerchantId.Value),
            PartyRatePolicyChanged x => (x.PartyId.Value, x.MerchantId.Value),
            RateQuoteEntered x => (x.QuoteId.Value, null),
            RateQuoteSuperseded x => (x.QuoteId.Value, null),
            TransactionPosted x => (x.TransactionId.Value, x.MerchantId.Value),
            TransactionReversed x => (x.TransactionId.Value, x.MerchantId.Value),
            CurrencyConversionPosted x => (x.ConversionId.Value, x.MerchantId.Value),
            DocumentReceived x => (x.DocumentId.Value, contextMerchant),
            DocumentAssigned x => (x.DocumentId.Value, x.MerchantId.Value),
            DocumentStatusChanged x => (x.DocumentId.Value, contextMerchant),
            DuplicateSuspected x => (x.DocumentId.Value, contextMerchant),
            ExtractionCompleted x => (x.DocumentId.Value, x.MerchantId.Value),
            ExtractedFieldCorrected x => (x.EntryId.Value, x.MerchantId.Value),
            ExtractedEntryApproved x => (x.EntryId.Value, x.MerchantId.Value),
            ExtractedEntryRejected x => (x.EntryId.Value, x.MerchantId.Value),
            StatementGenerated x => (x.StatementId.Value, x.MerchantId.Value),
            StatementDelivered x => (x.StatementId.Value, x.MerchantId.Value),
            _ => throw new InvalidOperationException($"No envelope for event {e.GetType().Name}."),
        };
        return new EventRow(Guid.CreateVersion7(), merchant, e.GetType().Name, aggregate, DomainJson.SerializeEvent(e), e.OccurredAt, actor);
    }
}
