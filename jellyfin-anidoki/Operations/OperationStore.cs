using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using jellyfin_anidoki.Execution;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using Microsoft.Data.Sqlite;

namespace jellyfin_anidoki.Operations;

/// <summary>
/// Decides, in the transaction that records an operation, whether it may start, and records what it is for.
/// </summary>
/// <returns>False to record nothing, because the work is already recorded.</returns>
public delegate bool OperationClaim(SqliteConnection connection, SqliteTransaction transaction, Guid operationId);

/// <summary>How far a watch's update got with one tracker, as it is stored.</summary>
internal enum TrackerProgress { Started, Finished }

/// <summary>
/// Persists operations and the outcome of each action in the plugin database. Every method throws
/// <see cref="InvalidOperationException"/> when the database is unavailable.
/// </summary>
public sealed class OperationStore(AniDokiDatabase database, TimeProvider clock) {
    /// <param name="previewOf">The preview an apply writes the selected rows of; null for anything else.</param>
    /// <param name="retryAttempt">Which attempt a <see cref="OperationKind.Retry"/> is; null for anything else.</param>
    /// <param name="retryOf">The operation a <see cref="OperationKind.Retry"/> follows; null for anything else.</param>
    public void Create(Guid id, Guid userId, OperationKind kind, string source, Guid? previewOf = null, int? retryAttempt = null, Guid? retryOf = null) {
        using var connection = database.Open();
        Insert(connection, null, id, userId, kind, source, previewOf, retryAttempt, retryOf);
    }

    /// <summary>Records the operation together with what it is for, both or neither.</summary>
    /// <returns>False when <paramref name="claim"/> refused, so nothing was recorded.</returns>
    public bool CreateClaimed(Guid id, Guid userId, OperationKind kind, string source, OperationClaim claim) {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!claim(connection, transaction, id))
            return false;
        Insert(connection, transaction, id, userId, kind, source, null, null, null);
        transaction.Commit();
        return true;
    }

    private void Insert(SqliteConnection connection, SqliteTransaction? transaction, Guid id, Guid userId, OperationKind kind, string source, Guid? previewOf, int? retryAttempt, Guid? retryOf) =>
        Execute(connection, transaction, "INSERT INTO operations (id, user_id, kind, state, source, created_utc, preview_of, retry_attempt, retry_of) VALUES ($id, $user, $kind, $state, $source, $now, $previewOf, $attempt, $retryOf)",
            ("$id", Id(id)), ("$user", Id(userId)), ("$kind", kind.ToString()), ("$state", nameof(OperationState.Queued)), ("$source", source), ("$now", Now()),
            ("$previewOf", previewOf is { } preview ? Id(preview) : DBNull.Value), ("$attempt", (object?)retryAttempt ?? DBNull.Value),
            ("$retryOf", retryOf is { } previous ? Id(previous) : DBNull.Value));

    public void MarkRunning(Guid id) =>
        Execute("UPDATE operations SET state = $state, started_utc = $now WHERE id = $id",
            ("$id", Id(id)), ("$state", nameof(OperationState.Running)), ("$now", Now()));

    public void SetProgress(Guid id, int done, int? total) =>
        Execute("UPDATE operations SET done = $done, total = $total WHERE id = $id",
            ("$id", Id(id)), ("$done", done), ("$total", (object?)total ?? DBNull.Value));

    public void AddAction(Guid id, int sequence, ProviderWriteOutcome outcome, OutcomeDetail? detail = null) =>
        Execute("""
            INSERT INTO operation_actions (operation_id, seq, provider, target_id, target_title, outcome, step, progress, status, meaningful,
                source_item, source_episode, target_episode, resolved_by, resolution_note, planned_change, planned_against, match_revision, preview_seq)
            VALUES ($id, $seq, $provider, $target, $title, $outcome, $step, $progress, $status, $meaningful,
                $sourceItem, $sourceEpisode, $targetEpisode, $resolvedBy, $note, $plannedChange, $plannedAgainst, $matchRevision, $previewSeq)
            """,
            ("$id", Id(id)), ("$seq", sequence), ("$provider", outcome.Provider.ToString()), ("$target", outcome.TargetId),
            ("$title", outcome.TargetTitle), ("$outcome", outcome.Kind.ToString()), ("$step", outcome.Step),
            ("$progress", (object?)outcome.ConfirmedProgress ?? DBNull.Value),
            ("$status", (object?)outcome.ConfirmedStatus?.ToString() ?? DBNull.Value),
            ("$meaningful", outcome.MeaningfulChange ? 1 : 0),
            ("$sourceItem", (object?)detail?.SourceItem?.ToString("D") ?? DBNull.Value),
            ("$sourceEpisode", (object?)detail?.SourceEpisode ?? DBNull.Value),
            ("$targetEpisode", (object?)detail?.TargetEpisode ?? DBNull.Value),
            ("$resolvedBy", (object?)detail?.By?.ToString() ?? DBNull.Value),
            ("$note", (object?)detail?.Note ?? DBNull.Value),
            ("$plannedChange", detail?.PlannedChange is { } change ? ActionJson.Write(change) : DBNull.Value),
            ("$plannedAgainst", detail?.PlannedAgainst is { } against ? ActionJson.Write(against) : DBNull.Value),
            ("$matchRevision", (object?)detail?.MatchRevision ?? DBNull.Value),
            ("$previewSeq", (object?)detail?.PreviewSeq ?? DBNull.Value));

    /// <summary>
    /// Notes how far a watch's update got with one tracker, for <see cref="CompletionLedger"/>: about to be written to, or done.
    /// Does nothing for an operation that is not a watch's current one.
    /// </summary>
    public void NoteTracker(Guid id, ApiName provider, bool finished) =>
        Execute("UPDATE watch_completions SET trackers = json_set(COALESCE(trackers, '{}'), '$.' || $provider, $progress) WHERE operation_id = $id",
            ("$id", Id(id)), ("$provider", provider.ToString()), ("$progress", (finished ? TrackerProgress.Finished : TrackerProgress.Started).ToString()));

    /// <summary>
    /// The entries, as they were before, that an operation and the ones it retried sent a change to, on one tracker. Changes the
    /// tracker certainly refused are left out.
    /// </summary>
    internal static EarlierRun Sent(SqliteConnection connection, Guid id, ApiName provider, bool cutOff) {
        using var command = connection.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE chain (id) AS (SELECT $id UNION SELECT o.retry_of FROM operations o JOIN chain ON o.id = chain.id WHERE o.retry_of IS NOT NULL)
            SELECT planned_against FROM operation_actions
            WHERE operation_id IN (SELECT id FROM chain) AND provider = $provider AND planned_change IS NOT NULL
                AND NOT (outcome = 'Failed' AND step <> 'transient')
            """;
        command.Parameters.AddWithValue("$id", Id(id));
        command.Parameters.AddWithValue("$provider", provider.ToString());
        using var reader = command.ExecuteReader();
        var entries = new List<EntryState>();
        while (reader.Read()) {
            if (!reader.IsDBNull(0) && Entry(reader.GetString(0)) is { } entry)
                entries.Add(entry);
            else
                cutOff = true;
        }
        return new EarlierRun(entries, cutOff);
    }

    private static EntryState? Entry(string json) {
        try {
            return ActionJson.Read<EntryState>(json);
        } catch (JsonException) {
            return null;
        }
    }

    public void Finish(Guid id, OperationState state, string? message) =>
        Execute("UPDATE operations SET state = $state, finished_utc = $now, message = $message WHERE id = $id",
            ("$id", Id(id)), ("$state", state.ToString()), ("$now", Now()), ("$message", (object?)message ?? DBNull.Value));

    public OperationView? Read(Guid id) {
        using var connection = database.Open();
        return Read(connection, Id(id));
    }

    /// <summary>One operation's actions in the order they were recorded, with the entry each was planned against.</summary>
    public IReadOnlyList<RecordedAction> ReadActions(Guid id) {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT provider, target_id, outcome, step, planned_against, meaningful, status, progress, planned_change, target_title
            FROM operation_actions WHERE operation_id = $id ORDER BY seq
            """;
        command.Parameters.AddWithValue("$id", Id(id));
        using var reader = command.ExecuteReader();
        var actions = new List<RecordedAction>();
        while (reader.Read())
            actions.Add(new RecordedAction(Enum.Parse<ApiName>(reader.GetString(0)), reader.GetString(1), Enum.Parse<OutcomeKind>(reader.GetString(2)),
                reader.GetString(3), reader.IsDBNull(4) ? null : ActionJson.Read<EntryState>(reader.GetString(4)),
                !reader.IsDBNull(5) && reader.GetInt64(5) != 0,
                !reader.IsDBNull(6) && Enum.TryParse(reader.GetString(6), out Status status) ? status : null,
                reader.IsDBNull(7) ? null : reader.GetInt32(7),
                reader.IsDBNull(8) ? null : ActionJson.Read<EntryChange>(reader.GetString(8)),
                reader.IsDBNull(9) ? "" : reader.GetString(9)));
        return actions;
    }

    public IReadOnlyList<OperationView> ReadForUser(Guid userId) {
        using var connection = database.Open();
        var ids = new List<string>();
        using (var command = connection.CreateCommand()) {
            command.CommandText = "SELECT id FROM operations WHERE user_id = $user ORDER BY created_utc DESC";
            command.Parameters.AddWithValue("$user", Id(userId));
            using var reader = command.ExecuteReader();
            while (reader.Read())
                ids.Add(reader.GetString(0));
        }
        var views = new List<OperationView>();
        foreach (string id in ids) {
            if (Read(connection, id) is { } view)
                views.Add(view);
        }
        return views;
    }

    public Guid? FindActive(Guid userId, OperationKind kind) {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM operations WHERE user_id = $user AND kind = $kind AND state IN ('Queued', 'Running') ORDER BY created_utc LIMIT 1";
        command.Parameters.AddWithValue("$user", Id(userId));
        command.Parameters.AddWithValue("$kind", kind.ToString());
        return command.ExecuteScalar() is string id ? Guid.Parse(id) : null;
    }

    /// <summary>
    /// Every action since <paramref name="since"/> that names the item it was for, oldest first: what each sync
    /// resolved to on each tracker. One user's, or everyone's when <paramref name="userId"/> is null.
    /// </summary>
    public IReadOnlyList<RecordedResolution> RecentResolutions(DateTimeOffset since, Guid? userId) {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT o.user_id, a.source_item, a.provider, a.outcome, a.resolution_note
            FROM operation_actions a JOIN operations o ON o.id = a.operation_id
            WHERE o.created_utc >= $since AND a.source_item IS NOT NULL AND ($user IS NULL OR o.user_id = $user)
            ORDER BY o.created_utc, a.operation_id, a.seq
            """;
        command.Parameters.AddWithValue("$since", Format(since));
        command.Parameters.AddWithValue("$user", userId is Guid user ? Id(user) : DBNull.Value);
        using var reader = command.ExecuteReader();
        var rows = new List<RecordedResolution>();
        while (reader.Read())
            rows.Add(new RecordedResolution(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        return rows;
    }

    /// <summary>Finishes operations a previous run left queued or running. They are not resumed.</summary>
    public int MarkInterrupted() =>
        Execute("UPDATE operations SET state = $state, finished_utc = $now, message = $message WHERE state IN ('Queued', 'Running')",
            ("$state", nameof(OperationState.Interrupted)), ("$now", Now()),
            ("$message", "Jellyfin stopped before this finished. Updates already sent were kept."));

    /// <summary>Removes finished operations and completions older than <paramref name="age"/>, except a watch's update that still has to run again.</summary>
    public int DeleteFinishedBefore(TimeSpan age) {
        string cutoff = Format(clock.GetUtcNow() - age);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        const string Old = $"""
            finished_utc IS NOT NULL AND finished_utc < $cutoff AND NOT (state = '{nameof(OperationState.Interrupted)}'
                AND EXISTS (SELECT 1 FROM watch_completions c WHERE c.operation_id = operations.id AND c.requeued < $replays))
            """;
        foreach (string table in new[] { "preview_rows", "resolution_check_rows", "operation_actions" }) {
            using var rows = connection.CreateCommand();
            rows.Transaction = transaction;
            rows.CommandText = $"DELETE FROM {table} WHERE operation_id IN (SELECT id FROM operations WHERE {Old})";
            rows.Parameters.AddWithValue("$cutoff", cutoff);
            rows.Parameters.AddWithValue("$replays", CompletionLedger.MaxReplays);
            rows.ExecuteNonQuery();
        }
        int removed;
        using (var operations = connection.CreateCommand()) {
            operations.Transaction = transaction;
            operations.CommandText = $"DELETE FROM operations WHERE {Old}";
            operations.Parameters.AddWithValue("$cutoff", cutoff);
            operations.Parameters.AddWithValue("$replays", CompletionLedger.MaxReplays);
            removed = operations.ExecuteNonQuery();
        }
        using (var completions = connection.CreateCommand()) {
            completions.Transaction = transaction;
            completions.CommandText = """
                DELETE FROM watch_completions WHERE completed_utc < $cutoff AND NOT (requeued < $replays
                    AND EXISTS (SELECT 1 FROM operations o WHERE o.id = operation_id AND o.state IN ('Queued', 'Running', 'Interrupted')))
                """;
            completions.Parameters.AddWithValue("$cutoff", cutoff);
            completions.Parameters.AddWithValue("$replays", CompletionLedger.MaxReplays);
            completions.ExecuteNonQuery();
        }
        transaction.Commit();
        return removed;
    }

    private static OperationView? Read(SqliteConnection connection, string id) {
        OperationView? view;
        using (var command = connection.CreateCommand()) {
            command.CommandText = "SELECT id, user_id, kind, state, source, created_utc, started_utc, finished_utc, message, done, total, preview_of, retry_attempt FROM operations WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return null;
            view = new OperationView(
                Guid.Parse(reader.GetString(0)),
                Guid.Parse(reader.GetString(1)),
                Enum.Parse<OperationKind>(reader.GetString(2)),
                Enum.Parse<OperationState>(reader.GetString(3)),
                reader.GetString(4),
                Parse(reader.GetString(5)),
                reader.IsDBNull(6) ? null : Parse(reader.GetString(6)),
                reader.IsDBNull(7) ? null : Parse(reader.GetString(7)),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetInt32(9),
                reader.IsDBNull(10) ? null : reader.GetInt32(10),
                new Dictionary<string, int>(),
                reader.IsDBNull(11) ? null : Guid.Parse(reader.GetString(11)),
                reader.IsDBNull(12) ? null : reader.GetInt32(12));
        }
        var counts = new Dictionary<string, int>();
        using (var command = connection.CreateCommand()) {
            command.CommandText = "SELECT outcome, COUNT(*) FROM operation_actions WHERE operation_id = $id GROUP BY outcome";
            command.Parameters.AddWithValue("$id", id);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                counts[reader.GetString(0)] = reader.GetInt32(1);
        }
        return view with { Counts = counts };
    }

    private int Execute(string sql, params (string Name, object Value)[] parameters) {
        using var connection = database.Open();
        return Execute(connection, null, sql, parameters);
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object Value)[] parameters) {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command.ExecuteNonQuery();
    }

    private string Now() => Format(clock.GetUtcNow());

    private static string Format(DateTimeOffset time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string Id(Guid id) => id.ToString("D");
}

/// <summary>One action of one operation, as <see cref="OperationStore.ReadActions"/> returns it.</summary>
/// <param name="PlannedAgainst">The entry as read before the write; null when nothing was read.</param>
/// <param name="Meaningful">The write changed what the tracker shows.</param>
/// <param name="ConfirmedStatus">The status the tracker acknowledged, if any.</param>
/// <param name="ConfirmedProgress">The progress the tracker acknowledged, if any.</param>
/// <param name="PlannedChange">The change that was written; null when nothing was planned.</param>
/// <param name="TargetTitle">The entry's title as the action recorded it.</param>
public sealed record RecordedAction(ApiName Provider, string TargetId, OutcomeKind Outcome, string Step, EntryState? PlannedAgainst,
    bool Meaningful = false, Status? ConfirmedStatus = null, int? ConfirmedProgress = null, EntryChange? PlannedChange = null,
    string TargetTitle = "");

/// <summary>One recorded action: who synced which item, on which tracker, and how it came out.</summary>
/// <param name="Provider">The tracker's <see cref="jellyfin_anidoki.Trackers.ApiName"/>, by name.</param>
/// <param name="Outcome">The <see cref="OutcomeKind"/>, by name.</param>
public sealed record RecordedResolution(Guid UserId, Guid SourceItem, string Provider, string Outcome, string? Note);
