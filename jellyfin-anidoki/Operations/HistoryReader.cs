using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;

namespace jellyfin_anidoki.Operations;

/// <summary>What one tracker's line in a history entry says; the pages word it.</summary>
public enum HistoryResultKind { Updated, Retrying, GaveUp, NeedsSignIn, Unconfirmed, Skipped, Unresolved, Failed }

/// <param name="Try">The try that updated the tracker, when a retry did: 2 for the first retry.</param>
/// <param name="Step">The planner's reason for a skip.</param>
/// <param name="RetryId">On a Retrying line, the queued retry it waits on, for Retry now (Phase 8 D9).</param>
/// <param name="Undo">On an Updated line, the writes Undo can restore (Phase 8 D10).</param>
public sealed record HistoryResult(
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("result")] string Result,
    [property: JsonPropertyName("try")] int? Try = null,
    [property: JsonPropertyName("step")] string? Step = null,
    [property: JsonPropertyName("retryId")] Guid? RetryId = null,
    [property: JsonPropertyName("undo")] HistoryUndo? Undo = null);

/// <summary>Phase 8 D10: what Undo on a line sends to <c>AniDoki/user/progress/undo</c>: the operation that wrote, and its targets.</summary>
/// <param name="OperationId">The update that wrote the tracker: the line's original update, or the retry that landed.</param>
/// <param name="Targets">The tracker's entries that write can restore, in the order they were written.</param>
public sealed record HistoryUndo(
    [property: JsonPropertyName("operationId")] Guid OperationId,
    [property: JsonPropertyName("targets")] IReadOnlyList<string> Targets);

/// <summary>One update from playback, a watched mark, a confirmed mark or an orphaned retry, with one line per tracker that did something.</summary>
/// <param name="Results">Empty when no tracker needed a change.</param>
public sealed record HistoryEntry(
    [property: JsonPropertyName("operationId")] Guid OperationId,
    [property: JsonPropertyName("userId")] Guid UserId,
    [property: JsonPropertyName("trigger")] string Trigger,
    [property: JsonPropertyName("whenUtc")] DateTimeOffset WhenUtc,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("episode")] int? Episode,
    [property: JsonPropertyName("results")] IReadOnlyList<HistoryResult> Results);

/// <param name="Total">How many entries all the pages hold, up to the cap.</param>
public sealed record HistoryPage(
    [property: JsonPropertyName("entries")] IReadOnlyList<HistoryEntry> Entries,
    [property: JsonPropertyName("more")] bool More,
    [property: JsonPropertyName("total")] int Total);

public sealed record AttentionView(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("sinceUtc")] DateTimeOffset SinceUtc,
    [property: JsonPropertyName("step")] string Step);

/// <param name="LastUpdateUtc">The newest change this tracker confirmed in retention; null when none.</param>
public sealed record TrackerActivity(
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("lastUpdateUtc")] DateTimeOffset? LastUpdateUtc,
    [property: JsonPropertyName("attention")] AttentionView? Attention);

/// <param name="LastUpdateUtc">The newest change on any tracker in retention; null when none.</param>
public sealed record UserActivity(
    [property: JsonPropertyName("userId")] Guid UserId,
    [property: JsonPropertyName("lastUpdateUtc")] DateTimeOffset? LastUpdateUtc,
    [property: JsonPropertyName("trackers")] IReadOnlyList<TrackerActivity> Trackers);

/// <summary>
/// D7: a user's recent updates and each tracker's last update, read from the operations tables. A retry is folded into the
/// update it followed (<c>operations.retry_of</c>), so its tracker's line shows the newest attempt. Every method throws
/// <see cref="InvalidOperationException"/> when storage is unavailable.
/// </summary>
public sealed class HistoryReader(AniDokiDatabase database, TimeProvider clock) {
    /// <summary>The most entries one user's pages can reach, newest first.</summary>
    public const int MaxEntries = 50;

    /// <summary>The most entries the admin's all-users pages can reach.</summary>
    public const int MaxEntriesAllUsers = 100;

    private static readonly string[] Listed = [nameof(OperationKind.Playback), nameof(OperationKind.WatchedToggle), nameof(OperationKind.ConfirmedManual), nameof(OperationKind.Retry),
        nameof(OperationKind.Edit)];

    // The line that wins when one tracker has several entries in one update.
    private static readonly HistoryResultKind[] Priority = [HistoryResultKind.NeedsSignIn, HistoryResultKind.GaveUp, HistoryResultKind.Retrying,
        HistoryResultKind.Failed, HistoryResultKind.Unconfirmed, HistoryResultKind.Updated, HistoryResultKind.Unresolved, HistoryResultKind.Skipped];

    private const string EpisodeMarker = " · episode ";

    private sealed record Action(string Provider, string Outcome, string Step, bool Meaningful, string TargetId = "", Status? ConfirmedStatus = null,
        EntryChange? PlannedChange = null, EntryState? PlannedAgainst = null);

    private sealed record Operation(string Id, Guid UserId, OperationKind Kind, string State, string Source, DateTimeOffset Created, DateTimeOffset? Finished,
        int? Attempt, string? RetryOf, List<Action> Actions) {
        public bool IsFinished => State is not (nameof(OperationState.Queued) or nameof(OperationState.Running));
    }

    /// <summary>One user's updates, or every user's when <paramref name="userId"/> is null (the admin's History).</summary>
    public HistoryPage Read(Guid? userId, int offset, int limit) {
        int max = userId == null ? MaxEntriesAllUsers : MaxEntries;
        offset = Math.Clamp(offset, 0, max);
        limit = Math.Clamp(limit, 1, max);
        var (operations, pending) = Load(userId);
        var byId = operations.ToDictionary(operation => operation.Id);
        var chains = new Dictionary<string, List<Operation>>();
        foreach (var operation in operations) {
            Operation root = operation;
            var seen = new HashSet<string> { root.Id };
            while (root.Kind == OperationKind.Retry && root.RetryOf is { } previous && byId.TryGetValue(previous, out var earlier) && seen.Add(earlier.Id))
                root = earlier;
            if (!chains.TryGetValue(root.Id, out var chain))
                chains[root.Id] = chain = [];
            if (operation != root)
                chain.Add(operation);
        }
        var entries = chains
            .Select(chain => (Root: byId[chain.Key], Retries: chain.Value))
            .Where(chain => chain.Root.IsFinished)
            .OrderByDescending(chain => chain.Root.Created)
            .Take(max)
            .ToList();
        DateTimeOffset now = clock.GetUtcNow();
        var page = entries.Skip(offset).Take(limit).Select(chain => Entry(chain.Root, chain.Retries, pending, now)).ToList();
        return new HistoryPage(page, offset + limit < entries.Count, entries.Count);
    }

    /// <summary>Each user's last update and attention per tracker; one user's, or everyone's when <paramref name="userId"/> is null.</summary>
    public IReadOnlyList<UserActivity> Activity(Guid? userId, IReadOnlyList<Attention> attention) {
        var updates = new List<(Guid User, string Provider, DateTimeOffset At)>();
        using (var connection = database.Open()) {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT o.user_id, a.provider, MAX(COALESCE(o.finished_utc, o.created_utc))
                FROM operation_actions a JOIN operations o ON o.id = a.operation_id
                WHERE a.outcome = 'Confirmed' AND a.meaningful = 1 AND ($user IS NULL OR o.user_id = $user)
                GROUP BY o.user_id, a.provider
                """;
            command.Parameters.AddWithValue("$user", userId is { } user ? user.ToString("D") : DBNull.Value);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                updates.Add((Guid.Parse(reader.GetString(0)), reader.GetString(1), Parse(reader.GetString(2))));
        }
        var users = updates.Select(update => update.User).Concat(attention.Select(item => item.UserId)).Distinct();
        if (userId is { } only)
            users = users.Append(only).Distinct();
        return users.Select(user => {
            var trackers = updates.Where(update => update.User == user).Select(update => update.Provider)
                .Concat(attention.Where(item => item.UserId == user).Select(item => item.Provider.ToString()))
                .Distinct()
                .Select(provider => new TrackerActivity(provider,
                    updates.Where(update => update.User == user && update.Provider == provider).Select(update => (DateTimeOffset?)update.At).FirstOrDefault(),
                    attention.Where(item => item.UserId == user && item.Provider.ToString() == provider)
                        .Select(item => new AttentionView(item.Kind.ToString(), item.Since, item.Step)).FirstOrDefault()))
                .OrderBy(tracker => Enum.TryParse(tracker.Provider, out ApiName api) ? (int)api : int.MaxValue)
                .ToList();
            DateTimeOffset? newest = trackers.Max(tracker => tracker.LastUpdateUtc);
            return new UserActivity(user, newest, trackers);
        }).ToList();
    }

    private sealed record PendingRetry(Guid Id, string Provider, string Operation);

    private (List<Operation> Operations, List<PendingRetry> Pending) Load(Guid? userId) {
        object user = userId is { } only ? only.ToString("D") : DBNull.Value;
        var operations = new Dictionary<string, Operation>();
        var pending = new List<PendingRetry>();
        using var connection = database.Open();
        using (var command = connection.CreateCommand()) {
            command.CommandText = $"""
                SELECT id, user_id, kind, state, source, created_utc, finished_utc, retry_attempt, retry_of FROM operations
                WHERE ($user IS NULL OR user_id = $user) AND created_utc >= $since AND kind IN ({string.Join(", ", Listed.Select(kind => $"'{kind}'"))})
                """;
            command.Parameters.AddWithValue("$user", user);
            command.Parameters.AddWithValue("$since", (clock.GetUtcNow() - OperationRunner.Retention).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            using var reader = command.ExecuteReader();
            while (reader.Read())
                operations[reader.GetString(0)] = new Operation(reader.GetString(0), Guid.Parse(reader.GetString(1)), Enum.Parse<OperationKind>(reader.GetString(2)),
                    reader.GetString(3), reader.GetString(4), Parse(reader.GetString(5)), reader.IsDBNull(6) ? null : Parse(reader.GetString(6)),
                    reader.IsDBNull(7) ? null : reader.GetInt32(7), reader.IsDBNull(8) ? null : reader.GetString(8), []);
        }
        using (var command = connection.CreateCommand()) {
            command.CommandText = """
                SELECT a.operation_id, a.provider, a.outcome, a.step, a.meaningful, a.target_id, a.status, a.planned_change, a.planned_against
                FROM operation_actions a JOIN operations o ON o.id = a.operation_id
                WHERE ($user IS NULL OR o.user_id = $user) ORDER BY a.operation_id, a.seq
                """;
            command.Parameters.AddWithValue("$user", user);
            using var reader = command.ExecuteReader();
            while (reader.Read()) {
                if (!operations.TryGetValue(reader.GetString(0), out var operation))
                    continue;
                string outcome = reader.GetString(2);
                bool meaningful = reader.GetInt32(4) == 1;
                // Only a meaningful confirmed write can be undone, so only its planned state is parsed.
                bool undoable = outcome == nameof(OutcomeKind.Confirmed) && meaningful;
                operation.Actions.Add(new Action(reader.GetString(1), outcome, reader.GetString(3), meaningful, reader.GetString(5),
                    undoable && !reader.IsDBNull(6) && Enum.TryParse(reader.GetString(6), out Status status) ? status : null,
                    undoable && !reader.IsDBNull(7) ? Stored<EntryChange>(reader.GetString(7)) : null,
                    undoable && !reader.IsDBNull(8) ? Stored<EntryState>(reader.GetString(8)) : null));
            }
        }
        using (var command = connection.CreateCommand()) {
            command.CommandText = "SELECT id, provider, last_operation_id FROM retries WHERE $user IS NULL OR user_id = $user";
            command.Parameters.AddWithValue("$user", user);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                pending.Add(new PendingRetry(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2)));
        }
        return (operations.Values.ToList(), pending);
    }

    private static HistoryEntry Entry(Operation root, List<Operation> retries, List<PendingRetry> pending, DateTimeOffset now) {
        var chainIds = retries.Select(retry => retry.Id).Append(root.Id).ToHashSet();
        var results = new List<HistoryResult>();
        foreach (string provider in root.Actions.Concat(retries.SelectMany(retry => retry.Actions)).Select(action => action.Provider).Distinct()) {
            // The newest finished attempt that reached this tracker decides its line.
            Operation decisive = retries.Where(retry => retry.IsFinished && retry.Actions.Any(action => action.Provider == provider))
                .OrderBy(retry => retry.Created).LastOrDefault() ?? root;
            Guid? retryId = pending.FirstOrDefault(row => row.Provider == provider && chainIds.Contains(row.Operation))?.Id;
            int? tryNumber = decisive.Kind == OperationKind.Retry && decisive.Attempt is { } attempt ? attempt + 1 : null;
            var candidates = decisive.Actions.Where(action => action.Provider == provider)
                .Select(action => Classify(action, decisive, retryId, tryNumber))
                .OfType<HistoryResult>()
                .ToList();
            if (candidates.Count == 0)
                continue;
            HistoryResult line = candidates.OrderBy(candidate => Array.IndexOf(Priority, Enum.Parse<HistoryResultKind>(candidate.Result))).First();
            results.Add(line.Result == nameof(HistoryResultKind.Updated) ? line with { Undo = Undo(decisive, provider, now) } : line);
        }
        results.Sort((left, right) => Order(left.Provider).CompareTo(Order(right.Provider)));
        var (title, episode) = Describe(root.Source);
        return new HistoryEntry(Guid.Parse(root.Id), root.UserId, root.Kind.ToString(), root.Finished ?? root.Created, title, episode, results);
    }

    private static HistoryResult? Classify(Action action, Operation source, Guid? retryId, int? tryNumber) {
        HistoryResultKind? kind = action.Outcome switch {
            "Confirmed" when action.Meaningful => HistoryResultKind.Updated,
            "Skipped" => HistoryResultKind.Skipped,
            "Unresolved" => HistoryResultKind.Unresolved,
            "Unconfirmed" => HistoryResultKind.Unconfirmed,
            "Failed" when action.Step == "unauthorized" => HistoryResultKind.NeedsSignIn,
            "Failed" when action.Step is "rate-limited" or "transient" => retryId != null ? HistoryResultKind.Retrying
                : source.Kind == OperationKind.Retry && source.Attempt >= RetryQueue.MaxAttempts ? HistoryResultKind.GaveUp
                : HistoryResultKind.Failed,
            "Failed" => HistoryResultKind.Failed,
            _ => null
        };
        return kind switch {
            null => null,
            HistoryResultKind.Updated => new HistoryResult(action.Provider, kind.Value.ToString(), tryNumber),
            HistoryResultKind.Skipped => new HistoryResult(action.Provider, kind.Value.ToString(), Step: action.Step),
            HistoryResultKind.GaveUp => new HistoryResult(action.Provider, kind.Value.ToString(), Step: action.Step),
            HistoryResultKind.Retrying => new HistoryResult(action.Provider, kind.Value.ToString(), RetryId: retryId),
            _ => new HistoryResult(action.Provider, kind.Value.ToString())
        };
    }

    /// <summary>
    /// Phase 8 D10: the writes of <paramref name="operation"/> to <paramref name="provider"/> that Undo can restore, by the toast's
    /// rules (<see cref="UndoEligibility"/>), or null when there are none, the operation is a day old, or there are more than
    /// one undo request takes (<see cref="Progress.ProgressUndo.MaxTargets"/>).
    /// </summary>
    private static HistoryUndo? Undo(Operation operation, string provider, DateTimeOffset now) {
        if (!UndoEligibility.Within(operation.Finished, now))
            return null;
        var targets = operation.Actions
            .Where(action => action.Provider == provider && Enum.TryParse(action.Outcome, out OutcomeKind outcome)
                && UndoEligibility.Allows(operation.Kind, outcome, action.Meaningful, action.ConfirmedStatus, action.PlannedChange, action.PlannedAgainst))
            .Select(action => action.TargetId)
            .Distinct()
            .ToList();
        return targets.Count is > 0 and <= Progress.ProgressUndo.MaxTargets ? new HistoryUndo(Guid.Parse(operation.Id), targets) : null;
    }

    /// <summary>Title and episode from <see cref="OperationSources.Describe"/>'s label: "Series · episode N", or a movie's name.</summary>
    internal static (string Title, int? Episode) Describe(string source) {
        int marker = source.LastIndexOf(EpisodeMarker, StringComparison.Ordinal);
        if (marker < 0)
            return (source, null);
        string number = source[(marker + EpisodeMarker.Length)..];
        return (source[..marker], int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int episode) ? episode : null);
    }

    /// <summary>A stored planned change or snapshot, or null when it cannot be read: that write just gets no Undo.</summary>
    private static T? Stored<T>(string json) where T : class {
        try {
            return ActionJson.Read<T>(json);
        } catch (System.Text.Json.JsonException) {
            return null;
        }
    }

    private static int Order(string provider) => Enum.TryParse(provider, out ApiName api) ? (int)api : int.MaxValue;

    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
