using System;
using System.Collections.Generic;
using System.Threading;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Trackers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Operations;

/// <summary>
/// What running work can see and record. Recording never throws: a sync must not fail because its history could
/// not be written.
/// </summary>
public sealed class OperationContext {
    private readonly OperationStore _store;
    private readonly ILogger _logger;
    private readonly List<ProviderWriteOutcome> _outcomes = new();
    private readonly Func<IReadOnlyCollection<ProviderWriteOutcome>, IReadOnlySet<ApiName>>? _settleRetries;
    private readonly object _retryLock = new();
    private IReadOnlySet<ApiName>? _retrying;

    /// <param name="settleRetries">Queues the retries of this operation's outcomes and returns the trackers that will be
    /// retried; null when the operation is never retried.</param>
    internal OperationContext(Guid operationId, Guid userId, OperationStore store, ILogger logger, CancellationToken cancellationToken,
        Func<IReadOnlyCollection<ProviderWriteOutcome>, IReadOnlySet<ApiName>>? settleRetries = null) {
        OperationId = operationId;
        UserId = userId;
        _store = store;
        _logger = logger;
        CancellationToken = cancellationToken;
        _settleRetries = settleRetries;
    }

    public Guid OperationId { get; }

    public Guid UserId { get; }

    /// <summary>Cancelled when someone cancels the operation or Jellyfin stops.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>Overrides the result derived from outcomes, for work that records none.</summary>
    public OperationState? Result { get; set; }

    /// <summary>A short explanation stored with the result.</summary>
    public string? Message { get; set; }

    public IReadOnlyList<ProviderWriteOutcome> Outcomes {
        get {
            lock (_outcomes)
                return _outcomes.ToArray();
        }
    }

    public void Record(ProviderWriteOutcome outcome, OutcomeDetail? detail = null) {
        int sequence;
        lock (_outcomes) {
            _outcomes.Add(outcome);
            sequence = _outcomes.Count;
        }
        try {
            _store.AddAction(OperationId, sequence, outcome, detail);
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            _logger.LogWarning("Could not record an outcome for operation {OperationId}: {ErrorMessage}", OperationId, error.Message);
        }
    }

    /// <summary>
    /// Settles this update's retries from the outcomes recorded so far, once: later calls return the first answer. Work that
    /// tells the user whether a tracker will be retried calls it after its update finished and before it says so; the runner
    /// calls it after any other update that finished. Never call it for an update that stopped early.
    /// </summary>
    /// <returns>The trackers the retry queue will try again; empty when the operation is never retried.</returns>
    public IReadOnlySet<ApiName> SettleRetries() {
        lock (_retryLock)
            return _retrying ??= _settleRetries?.Invoke(Outcomes) ?? new HashSet<ApiName>();
    }

    /// <summary>Settles with no retries: for work that stopped early yet returns normally, and says nothing will be retried.</summary>
    public void ForgoRetries() {
        lock (_retryLock)
            _retrying ??= new HashSet<ApiName>();
    }

    /// <summary>Notes that a tracker is about to be written to, or that it needs nothing more, so a restart repeats only what is left.</summary>
    public void NoteTracker(ApiName provider, bool finished) {
        try {
            _store.NoteTracker(OperationId, provider, finished);
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            _logger.LogWarning("({Provider}) Could not record the tracker's progress for operation {OperationId}: {ErrorMessage}", provider, OperationId, error.Message);
        }
    }

    public void ReportProgress(int done, int? total) {
        try {
            _store.SetProgress(OperationId, done, total);
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            _logger.LogWarning("Could not record progress for operation {OperationId}: {ErrorMessage}", OperationId, error.Message);
        }
    }
}
