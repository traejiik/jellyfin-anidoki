using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using jellyfin_anidoki.Execution;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki.Trackers;
using Microsoft.Data.Sqlite;

namespace jellyfin_anidoki.Playback;

/// <summary>What produced a completion. <see cref="Threshold"/> is a user's completion percentage, passed during playback or by the stop.</summary>
public enum CompletionTrigger { Threshold, Stop, Toggle, ConfirmedManual }

/// <summary>One recorded completion: this user finished this item, by this trigger.</summary>
public sealed record WatchCompletion(Guid Id, Guid UserId, Guid ItemId, string CycleKey, CompletionTrigger Trigger,
    DateTimeOffset CompletedUtc, Guid? OperationId);

/// <summary>A stored watch that counted but has no completion.</summary>
public sealed record UnrecordedWatch(Guid WatchId, Guid UserId, Guid ItemId, DateTimeOffset LastPlayedUtc);

/// <summary>
/// The durable record of finished watches that every trigger asks before it enqueues an operation, so one watch
/// updates trackers once. Every method throws <see cref="InvalidOperationException"/> when the database is unavailable.
/// </summary>
public sealed class CompletionLedger(AniDokiDatabase database, TimeProvider clock) {
    /// <summary>How long a completion keeps a later watched toggle or manual mark of the same item from writing again.</summary>
    public static readonly TimeSpan DedupeWindow = TimeSpan.FromHours(6);

    /// <summary>How many times an update that restarts keep cutting off is run again, so one that stops the server cannot do so for ever.</summary>
    public const int MaxReplays = 3;

    /// <summary>
    /// Claims a completion for the operation that will update the trackers, unless its watch or watch cycle already has one, or,
    /// with <paramref name="window"/>, the user has a completion for the item within it. For <see cref="OperationRunner.EnqueueOnce"/>,
    /// which records both in one transaction, so two reports milliseconds apart cannot both pass and none is recorded without its
    /// operation. The stored watch is closed with it.
    /// </summary>
    public OperationClaim Once(Guid userId, Guid itemId, string cycleKey, CompletionTrigger trigger, TimeSpan? window = null, Guid? watchId = null) =>
        (connection, transaction, operationId) => Record(connection, transaction, userId, itemId, cycleKey, trigger, operationId, window, watchId);

    /// <summary>
    /// Claims a completion of <see cref="Interrupted"/> for the operation that runs it again. It refuses when another has claimed it
    /// since, or when it was marked unwatched.
    /// </summary>
    public OperationClaim Again(WatchCompletion completion) => (connection, transaction, operationId) =>
        Execute(connection, transaction, """
            UPDATE watch_completions SET requeued = requeued + 1, operation_id = $operation WHERE id = $id AND operation_id = $interrupted AND requeued < $replays
            """, ("$id", Id(completion.Id)), ("$operation", Id(operationId)), ("$interrupted", completion.OperationId is { } interrupted ? Id(interrupted) : DBNull.Value),
            ("$replays", MaxReplays)) > 0;

    /// <summary>Test seam: records a completion alone, as versions before 3.0.0 did before they created its operation.</summary>
    internal bool TryRecord(Guid userId, Guid itemId, string cycleKey, CompletionTrigger trigger, Guid operationId, TimeSpan? window = null) {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!Record(connection, transaction, userId, itemId, cycleKey, trigger, operationId, window, null))
            return false;
        transaction.Commit();
        return true;
    }

    private bool Record(SqliteConnection connection, SqliteTransaction transaction, Guid userId, Guid itemId, string cycleKey, CompletionTrigger trigger, Guid operationId,
        TimeSpan? window, Guid? watchId) {
        DateTimeOffset now = clock.GetUtcNow();
        object watch = watchId is { } id ? Id(id) : DBNull.Value;
        using (var check = connection.CreateCommand()) {
            check.Transaction = transaction;
            check.CommandText = """
                SELECT COUNT(*) FROM watch_completions
                WHERE user_id = $user AND item_id = $item AND (cycle_key = $cycle OR watch_id = $watch OR ($since IS NOT NULL AND completed_utc >= $since))
                """;
            check.Parameters.AddWithValue("$user", Id(userId));
            check.Parameters.AddWithValue("$item", Id(itemId));
            check.Parameters.AddWithValue("$cycle", cycleKey);
            check.Parameters.AddWithValue("$watch", watch);
            check.Parameters.AddWithValue("$since", window is { } span ? Format(now - span) : DBNull.Value);
            if ((long)check.ExecuteScalar()! > 0)
                return false;
        }
        Execute(connection, transaction, """
            INSERT INTO watch_completions (id, user_id, item_id, cycle_key, trigger, completed_utc, operation_id, watch_id)
            VALUES ($id, $user, $item, $cycle, $trigger, $now, $operation, $watch)
            """, ("$id", Id(Guid.NewGuid())), ("$user", Id(userId)), ("$item", Id(itemId)), ("$cycle", cycleKey), ("$trigger", trigger.ToString()),
            ("$now", Format(now)), ("$operation", Id(operationId)), ("$watch", watch));
        if (watchId is { } counted)
            Close(connection, transaction, counted);
        return true;
    }

    /// <summary>The user's completions of the item within <paramref name="window"/>, newest first.</summary>
    public IReadOnlyList<WatchCompletion> RecentFor(Guid userId, Guid itemId, TimeSpan window) =>
        Query("""
            SELECT id, user_id, item_id, cycle_key, trigger, completed_utc, operation_id FROM watch_completions
            WHERE user_id = $user AND item_id = $item AND completed_utc >= $since ORDER BY completed_utc DESC
            """, ("$user", Id(userId)), ("$item", Id(itemId)), ("$since", Format(clock.GetUtcNow() - window)));

    /// <summary>Forgets the user's completions of the item after it is marked unwatched, so the next watch counts.</summary>
    /// <returns>How many completions were removed.</returns>
    public int EndWindow(Guid userId, Guid itemId) {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM watch_completions WHERE user_id = $user AND item_id = $item";
        command.Parameters.AddWithValue("$user", Id(userId));
        command.Parameters.AddWithValue("$item", Id(itemId));
        return command.ExecuteNonQuery();
    }

    /// <summary>Completions whose operation a restart interrupted, except those run again <see cref="MaxReplays"/> times, oldest first.</summary>
    public IReadOnlyList<WatchCompletion> Interrupted() =>
        Query("""
            SELECT c.id, c.user_id, c.item_id, c.cycle_key, c.trigger, c.completed_utc, c.operation_id
            FROM watch_completions c JOIN operations o ON o.id = c.operation_id
            WHERE c.requeued < $replays AND o.state = $state ORDER BY c.completed_utc
            """, ("$replays", MaxReplays), ("$state", nameof(OperationState.Interrupted)));

    /// <summary>What the interrupted runs of a completion did, so running it again asks only the trackers that were left.</summary>
    public EarlierRuns Earlier(WatchCompletion completion) {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT p.key, p.value FROM watch_completions c, json_each(c.trackers) p WHERE c.id = $id";
        command.Parameters.AddWithValue("$id", Id(completion.Id));
        var finished = new HashSet<ApiName>();
        var started = new List<ApiName>();
        using (SqliteDataReader reader = command.ExecuteReader()) {
            while (reader.Read()) {
                if (!Enum.TryParse(reader.GetString(0), out ApiName provider))
                    continue;
                if (reader.GetString(1) == nameof(TrackerProgress.Finished))
                    finished.Add(provider);
                else
                    started.Add(provider);
            }
        }
        return new EarlierRuns(finished, started.ToDictionary(provider => provider, provider => completion.OperationId is { } operation
            ? OperationStore.Sent(connection, operation, provider, true) : new EarlierRun([], true)));
    }

    /// <summary>Gives up on an interrupted completion, because its item is gone.</summary>
    public void Abandon(Guid completionId) {
        using var connection = database.Open();
        Execute(connection, null, "UPDATE watch_completions SET requeued = $replays WHERE id = $id", ("$id", Id(completionId)), ("$replays", MaxReplays));
    }

    /// <summary>
    /// Stored watches that counted while no completion could be recorded for them, oldest first. One older than
    /// <see cref="OperationRunner.Retention"/> is left alone, because its completion may have been removed since.
    /// </summary>
    public IReadOnlyList<UnrecordedWatch> Unrecorded() {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT w.id, w.user_id, w.item_id, w.last_played_utc FROM watch_checkpoints w
            WHERE w.state = $finished AND w.last_played_utc >= $since AND NOT EXISTS (SELECT 1 FROM watch_completions c WHERE c.watch_id = w.id)
            ORDER BY w.last_played_utc
            """;
        command.Parameters.AddWithValue("$finished", nameof(CheckpointState.Finished));
        command.Parameters.AddWithValue("$since", Format(clock.GetUtcNow() - OperationRunner.Retention));
        using SqliteDataReader reader = command.ExecuteReader();
        var rows = new List<UnrecordedWatch>();
        while (reader.Read())
            rows.Add(new UnrecordedWatch(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)), Time(reader.GetString(3))));
        return rows;
    }

    /// <summary>Claims a completion for a watch of <see cref="Unrecorded"/>, unless the user has finished the item again since.</summary>
    public OperationClaim Late(UnrecordedWatch watch) =>
        Once(watch.UserId, watch.ItemId, watch.WatchId.ToString("N"), CompletionTrigger.Stop, clock.GetUtcNow() - watch.LastPlayedUtc, watch.WatchId);

    /// <summary>Closes a stored watch that needs no update any more.</summary>
    public void Close(Guid watchId) {
        using var connection = database.Open();
        Close(connection, null, watchId);
    }

    private static void Close(SqliteConnection connection, SqliteTransaction? transaction, Guid watchId) =>
        Execute(connection, transaction, "UPDATE watch_checkpoints SET state = $closed WHERE id = $id AND state = $finished",
            ("$id", Id(watchId)), ("$closed", nameof(CheckpointState.Closed)), ("$finished", nameof(CheckpointState.Finished)));

    private static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object Value)[] parameters) {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command.ExecuteNonQuery();
    }

    private IReadOnlyList<WatchCompletion> Query(string sql, params (string Name, object Value)[] parameters) {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        using SqliteDataReader reader = command.ExecuteReader();
        var rows = new List<WatchCompletion>();
        while (reader.Read())
            rows.Add(new WatchCompletion(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)),
                reader.GetString(3), Enum.Parse<CompletionTrigger>(reader.GetString(4)),
                Time(reader.GetString(5)),
                reader.IsDBNull(6) ? null : Guid.Parse(reader.GetString(6))));
        return rows;
    }

    private static string Format(DateTimeOffset time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Time(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string Id(Guid id) => id.ToString("D");
}
