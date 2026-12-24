using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using jellyfin_anidoki.Logging;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Playback;

/// <summary>
/// Writes watch checkpoints on another thread, because playback events must not wait for the database. Changes are made in the
/// order they were added; of several saves of one watch only the latest is written. A failure never reaches playback: the
/// changes wait for the next one.
/// </summary>
public sealed class WatchCheckpointWriter(WatchCheckpointStore store, ILogger<WatchCheckpointWriter> logger) {
    private readonly object _lock = new();
    private List<CheckpointChange> _waiting = [];
    private Task _work = Task.CompletedTask;
    private bool _writing;

    /// <summary>The user's stored watches of the item, or none when they cannot be read.</summary>
    public IReadOnlyList<WatchCheckpoint> Load(Guid userId, Guid itemId) {
        try {
            return store.Load(userId, itemId);
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            logger.LogDebug("Could not read unfinished episodes: {ErrorMessage}", error.Message);
            return [];
        }
    }

    /// <summary>Queues changes that belong together; they are written in one transaction.</summary>
    public void Add(params IReadOnlyList<CheckpointChange> changes) {
        lock (_lock) {
            foreach (CheckpointChange change in changes) {
                _waiting.RemoveAll(waiting => Replaces(change, waiting));
                _waiting.Add(change);
            }
            Start();
        }
    }

    /// <summary>Completes when everything added so far was written or has failed. What had failed before is tried again.</summary>
    public Task Flush() {
        lock (_lock) {
            Start();
            return _work;
        }
    }

    /// <summary>Notes that a watch had too many stretches to keep them all.</summary>
    public void LogTrimmed(Guid watchId) {
        using IDisposable? label = logger.Label("Playback", watchId);
        logger.LogDebug("Dropped the shortest watched parts: more than {Limit}", WatchCoverage.MaxRanges);
    }

    private void Start() {
        if (_writing || _waiting.Count == 0)
            return;
        _writing = true;
        _work = Task.Run(Write);
    }

    private void Write() {
        while (true) {
            List<CheckpointChange> batch;
            lock (_lock) {
                batch = _waiting;
                _waiting = [];
                if (batch.Count == 0) {
                    _writing = false;
                    return;
                }
            }
            try {
                int evicted = store.Apply(batch);
                if (evicted > 0)
                    logger.LogDebug("Forgot the {Count} oldest unfinished {Noun}: more than {Limit} for one user", evicted, LogText.Plural(evicted, "episode"), WatchCheckpointStore.MaxPartialPerUser);
            } catch (Exception error) {
                logger.LogDebug("Could not save unfinished episodes: {ErrorMessage}", error.Message);
                lock (_lock) {
                    // Without a database there is nothing to wait for.
                    if (error is not InvalidOperationException)
                        _waiting.InsertRange(0, batch.Where(old => !_waiting.Exists(newer => Replaces(newer, old))).ToList());
                    _writing = false;
                }
                return;
            }
        }
    }

    private static bool Replaces(CheckpointChange newer, CheckpointChange older) => newer is CheckpointChange.Save save
        ? older is CheckpointChange.Save same && same.Row.Id == save.Row.Id : newer == older;
}
