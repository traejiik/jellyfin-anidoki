using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Playback;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.ManualMarks;

/// <summary>Hands confirmed manual marks to the operation runner, which runs them one at a time per user.</summary>
public sealed class ManualMarkWorker(ManualMarkQueue queue, ManualMarkStore store, ManualMarkService service, OperationRunner runner,
    CompletionLedger ledger, ILogger<ManualMarkWorker> logger) : BackgroundService {
    protected override async Task ExecuteAsync(CancellationToken cancellation) {
        await foreach (var operationId in queue.Channel.Reader.ReadAllAsync(cancellation)) {
            var request = store.QueuedRequest(operationId);
            if (request == null)
                continue;
            string source = request.SourceEpisode is { } episode ? $"{request.SourceTitle} · episode {episode}" : request.SourceTitle;
            // A mark confirmed within the window of a completion of the same item is dropped.
            var claim = ledger.Once(request.UserId, request.SourceItemId, operationId.ToString("N"), CompletionTrigger.ConfirmedManual, CompletionLedger.DedupeWindow);
            switch (runner.EnqueueOnce(request.UserId, OperationKind.ConfirmedManual, source, operation => service.Execute(operationId, operation), claim, operationId,
                new RetrySubject(request.SourceItemId, OperationKind.ConfirmedManual), "a confirmed mark")) {
                case OperationRunner.Admission.Duplicate:
                    logger.LogDebug("Dropped the confirmed mark for {Title}, because a recent watch already updated trackers", request.SourceTitle);
                    // The in-memory prompt says no further confirmation is needed, as it does after a playback update.
                    store.Supersede(request.UserId, request.SourceItemId);
                    break;
                case OperationRunner.Admission.Unavailable(var error):
                    store.Complete(operationId, ManualMarkState.Failed, [], "AniDoki storage is unavailable, so trackers were not updated.");
                    logger.LogWarning("Did not update {Subject}: AniDoki database unavailable ({ErrorMessage})", OperationSources.Quoted(source), error);
                    break;
            }
        }
    }
}
