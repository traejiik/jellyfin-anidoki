using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using jellyfin_anidoki.Storage;
using Microsoft.Data.Sqlite;

namespace jellyfin_anidoki.Playback;

/// <summary>
/// Stores what was watched of each unfinished item, and which players have a finished one still open, so both survive a
/// restart (D6, D14). Every method throws <see cref="InvalidOperationException"/> when the database is unavailable.
/// </summary>
public sealed class WatchCheckpointStore(AniDokiDatabase database) {
    /// <summary>The most unfinished watches kept for one user (D12); past it, the ones played longest ago go.</summary>
    public const int MaxPartialPerUser = 500;

    /// <summary>The user's stored watches of the item, the one played last first. A row that cannot be read is removed.</summary>
    public IReadOnlyList<WatchCheckpoint> Load(Guid userId, Guid itemId) {
        using var connection = database.Open();
        var rows = new List<WatchCheckpoint>();
        var damaged = new List<string>();
        using (var command = connection.CreateCommand()) {
            command.CommandText = """
                SELECT id, player, source, runtime_ticks, position_ticks, coverage, last_played_utc, state, revision FROM watch_checkpoints
                WHERE item_id = $item AND user_id = $user ORDER BY last_played_utc DESC, id
                """;
            command.Parameters.AddWithValue("$user", Id(userId));
            command.Parameters.AddWithValue("$item", Id(itemId));
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read()) {
                string id = reader.GetString(0);
                if (Guid.TryParse(id, out Guid watch) && WatchCoverage.Read(reader.GetString(5)) is { } coverage
                    && DateTimeOffset.TryParse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset played)
                    && Enum.TryParse(reader.GetString(7), out CheckpointState state) && Enum.IsDefined(state))
                    rows.Add(new WatchCheckpoint(watch, userId, itemId, reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt64(3),
                        reader.GetInt64(4), coverage, played, state, reader.GetInt64(8)));
                else
                    damaged.Add(id);
            }
        }
        foreach (string id in damaged)
            Execute(connection, null, "DELETE FROM watch_checkpoints WHERE id = $id", ("$id", id));
        return rows;
    }

    /// <summary>Makes the changes in order, all or none.</summary>
    /// <returns>How many unfinished watches were dropped to stay within <see cref="MaxPartialPerUser"/>.</returns>
    public int Apply(IReadOnlyList<CheckpointChange> changes) {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        foreach (CheckpointChange change in changes) {
            switch (change) {
                case CheckpointChange.Save(var row):
                    Save(connection, transaction, row);
                    break;
                case CheckpointChange.Forget(var id):
                    Execute(connection, transaction, "DELETE FROM watch_checkpoints WHERE id = $id", ("$id", Id(id)));
                    break;
                case CheckpointChange.ForgetUnfinished(var user, var item):
                    Execute(connection, transaction, "DELETE FROM watch_checkpoints WHERE item_id = $item AND user_id = $user AND state <> $closed",
                        ("$item", Id(item)), ("$user", Id(user)), ("$closed", nameof(CheckpointState.Closed)));
                    break;
                case CheckpointChange.ForgetUser(var user):
                    Execute(connection, transaction, "DELETE FROM watch_checkpoints WHERE user_id = $user", ("$user", Id(user)));
                    break;
                case CheckpointChange.ForgetItem(var item):
                    Execute(connection, transaction, "DELETE FROM watch_checkpoints WHERE item_id = $item", ("$item", Id(item)));
                    break;
            }
        }
        int evicted = changes.OfType<CheckpointChange.Save>().Where(save => save.Row.State == CheckpointState.Partial).Select(save => save.Row.UserId).Distinct()
            .Sum(user => Execute(connection, transaction, """
                DELETE FROM watch_checkpoints WHERE id IN (
                    SELECT id FROM watch_checkpoints WHERE user_id = $user AND state = $partial ORDER BY last_played_utc DESC, id LIMIT -1 OFFSET $kept)
                """, ("$user", Id(user)), ("$partial", nameof(CheckpointState.Partial)), ("$kept", MaxPartialPerUser)));
        transaction.Commit();
        return evicted;
    }

    private static void Save(SqliteConnection connection, SqliteTransaction transaction, WatchCheckpoint row) {
        Execute(connection, transaction, """
            INSERT INTO watch_checkpoints (id, user_id, item_id, player, source, runtime_ticks, position_ticks, coverage, last_played_utc, state, revision)
            VALUES ($id, $user, $item, $player, $source, $runtime, $position, $coverage, $played, $state, $revision)
            ON CONFLICT (id) DO UPDATE SET player = excluded.player, source = excluded.source, runtime_ticks = excluded.runtime_ticks,
                position_ticks = excluded.position_ticks, coverage = excluded.coverage, last_played_utc = excluded.last_played_utc,
                state = excluded.state, revision = excluded.revision
            WHERE excluded.revision > watch_checkpoints.revision
            """, ("$id", Id(row.Id)), ("$user", Id(row.UserId)), ("$item", Id(row.ItemId)), ("$player", row.Player), ("$source", row.Source),
            ("$runtime", row.RuntimeTicks is { } runtime ? runtime : DBNull.Value), ("$position", row.PositionTicks), ("$coverage", row.Coverage.Write()),
            ("$played", row.LastPlayedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)), ("$state", row.State.ToString()), ("$revision", row.Revision));
        // A player needs only its latest closed watch of an item.
        if (row.State == CheckpointState.Closed)
            Execute(connection, transaction, """
                DELETE FROM watch_checkpoints WHERE item_id = $item AND user_id = $user AND player = $player AND state = $closed AND id <> $id
                """, ("$item", Id(row.ItemId)), ("$user", Id(row.UserId)), ("$player", row.Player), ("$closed", nameof(CheckpointState.Closed)), ("$id", Id(row.Id)));
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object Value)[] parameters) {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command.ExecuteNonQuery();
    }

    private static string Id(Guid id) => id.ToString("D");
}
