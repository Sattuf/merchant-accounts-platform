using System.Threading.Channels;
using Platform.Application;
using Platform.Domain.SharedKernel;

namespace Platform.Api;

/// <summary>Reads queued documents one at a time in the background. Documents left in Processing by a restart are read again.</summary>
internal sealed class ExtractionWorker(AiExtractionService service, ILogger<ExtractionWorker> log) : BackgroundService, IExtractionQueue
{
    private readonly Channel<DocumentId> _queue = Channel.CreateUnbounded<DocumentId>(new UnboundedChannelOptions { SingleReader = true });

    public void Enqueue(DocumentId id) => _queue.Writer.TryWrite(id);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            foreach (var id in await service.PendingAsync(stoppingToken)) Enqueue(id);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError(e, "Could not list documents waiting for AI extraction");
        }

        await foreach (var id in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await service.ProcessAsync(id, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // The document stays in Processing; it is read again on the next start or a new request.
                log.LogError(e, "AI extraction of document {DocumentId} failed", id.Value);
            }
        }
    }
}
