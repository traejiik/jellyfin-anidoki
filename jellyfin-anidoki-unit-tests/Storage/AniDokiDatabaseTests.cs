using System;
using System.IO;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki.Trackers.Simkl;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using jellyfin_anidoki_unit_tests.Trackers.Kitsu;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Storage;

[TestFixture]
public class AniDokiDatabaseTests {
    private string _directory = null!;

    [SetUp]
    public void SetUp() {
        _directory = Path.Combine(Path.GetTempPath(), "anidoki-database-" + Guid.NewGuid());
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    [Test]
    public void NewDatabaseIsCreatedAtTheLatestSchema() {
        var database = new AniDokiDatabase(Path.Combine(_directory, "AniDoki", "anidoki.db"));

        Assert.That(database.IsAvailable, Is.True, database.Failure);
        Assert.That(File.Exists(database.FilePath), Is.True);
        Assert.That(SchemaVersion(database), Is.EqualTo(StorageMigrations.Latest));
    }

    [Test]
    public void ReopeningDoesNotRepeatMigrations() {
        string path = Path.Combine(_directory, "anidoki.db");
        _ = new AniDokiDatabase(path);

        var reopened = new AniDokiDatabase(path);

        using var connection = reopened.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM schema_version";
        Assert.That((long)command.ExecuteScalar()!, Is.EqualTo(StorageMigrations.All.Length));
    }

    [Test]
    public void DatabaseFromANewerPluginIsReportedUnavailable() {
        string path = Path.Combine(_directory, "anidoki.db");
        Run(new AniDokiDatabase(path),
            $"INSERT INTO schema_version (version) VALUES ({StorageMigrations.Latest + 1})",
            $"UPDATE schema_compat SET min_reader = {StorageMigrations.Latest + 1}");

        var reopened = new AniDokiDatabase(path);

        Assert.That(reopened.IsAvailable, Is.False);
        Assert.That(reopened.Failure, Does.Contain("newer"));
        Assert.Throws<InvalidOperationException>(() => reopened.Open());
    }

    [Test]
    public void NewerDatabaseWithoutACompatibilityMarkerIsReportedUnavailable() {
        string path = Path.Combine(_directory, "anidoki.db");
        Run(new AniDokiDatabase(path),
            $"INSERT INTO schema_version (version) VALUES ({StorageMigrations.Latest + 1})",
            "DROP TABLE schema_compat");

        var reopened = new AniDokiDatabase(path);

        Assert.That(reopened.IsAvailable, Is.False);
        Assert.That(reopened.Failure, Does.Contain("newer"));
    }

    [Test]
    public void NewerDatabaseThisVersionCanReadOpensUntouched() {
        string path = Path.Combine(_directory, "anidoki.db");
        Run(new AniDokiDatabase(path), $"INSERT INTO schema_version (version) VALUES ({StorageMigrations.Latest + 1})");

        var reopened = new AniDokiDatabase(path);

        Assert.That(reopened.IsAvailable, Is.True, reopened.Failure);
        Assert.That(SchemaVersion(reopened), Is.EqualTo(StorageMigrations.Latest + 1));
    }

    [Test]
    public void VersionThreeDatabaseKeepsItsRowsAndGainsTheColumns() {
        string path = Path.Combine(_directory, "anidoki.db");
        CreateAtVersion(path, 3);
        using (var connection = Connect(path)) {
            Execute(connection, """
                INSERT INTO operation_actions (operation_id, seq, provider, target_id, target_title, outcome, step, meaningful)
                VALUES ('op', 1, 'AniList', '500', 'Fixture Show', 'Confirmed', 'progress', 1)
                """);
        }

        var database = new AniDokiDatabase(path);

        Assert.That(database.IsAvailable, Is.True, database.Failure);
        Assert.That(SchemaVersion(database), Is.EqualTo(StorageMigrations.Latest));
        using var open = database.Open();
        using var command = open.CreateCommand();
        command.CommandText = "SELECT target_title, source_item, source_episode, target_episode, resolved_by, resolution_note, planned_change, planned_against FROM operation_actions";
        using var reader = command.ExecuteReader();
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetString(0), Is.EqualTo("Fixture Show"));
        for (int column = 1; column < reader.FieldCount; column++)
            Assert.That(reader.IsDBNull(column), Is.True, reader.GetName(column));
    }

    [Test]
    public void MigrationFourMarksItsOwnVersionAsTheMinimumReader() {
        var database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));

        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT min_reader FROM schema_compat";
        Assert.That((long)command.ExecuteScalar()!, Is.EqualTo(4));
    }

    [Test]
    public void VersionFourDatabaseKeepsItsRowsAndGainsTheMatchTables() {
        string path = Path.Combine(_directory, "anidoki.db");
        CreateAtVersion(path, 4);
        using (var connection = Connect(path)) {
            Execute(connection, """
                INSERT INTO operation_actions (operation_id, seq, provider, target_id, target_title, outcome, step, meaningful, resolved_by)
                VALUES ('op', 1, 'AniList', '500', 'Fixture Show', 'Confirmed', 'progress', 1, 'Ids')
                """);
        }

        var database = new AniDokiDatabase(path);

        Assert.That(database.IsAvailable, Is.True, database.Failure);
        Assert.That(SchemaVersion(database), Is.EqualTo(StorageMigrations.Latest));
        using var open = database.Open();
        using (var command = open.CreateCommand()) {
            command.CommandText = "SELECT resolved_by, match_revision FROM operation_actions";
            using var reader = command.ExecuteReader();
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetString(0), Is.EqualTo("Ids"));
            Assert.That(reader.IsDBNull(1), Is.True);
        }
        foreach (string table in new[] { "match_sources", "matches", "match_ranges", "match_exceptions", "match_revisions", "resolution_check_rows" }) {
            using var command = open.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table}";
            Assert.That((long)command.ExecuteScalar()!, Is.Zero, table);
        }
    }

    [Test]
    public void MigratingFromVersionThreeRunsFourAndFiveTogether() {
        string path = Path.Combine(_directory, "anidoki.db");
        CreateAtVersion(path, 3);

        var database = new AniDokiDatabase(path);

        Assert.That(database.IsAvailable, Is.True, database.Failure);
        using var open = database.Open();
        using var command = open.CreateCommand();
        command.CommandText = "SELECT version FROM schema_version WHERE version > 3 ORDER BY version";
        using var reader = command.ExecuteReader();
        Assert.That(reader.Read() && reader.GetInt64(0) == 4 && reader.Read() && reader.GetInt64(0) == 5, Is.True);
    }

    [Test]
    public void MatchTablesLeaveTheMinimumReaderAtFourSoVersionFourCanStillOpen() {
        var database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));

        Assert.That(StorageMigrations.Latest, Is.GreaterThanOrEqualTo(5));
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM schema_compat WHERE min_reader > 4";
        Assert.That((long)command.ExecuteScalar()!, Is.Zero);
    }

    [Test]
    public void VersionFiveDatabaseKeepsItsOperationsAndGainsThePreviewTable() {
        string path = Path.Combine(_directory, "anidoki.db");
        CreateAtVersion(path, 5);
        using (var connection = Connect(path)) {
            Execute(connection, """
                INSERT INTO operations (id, user_id, kind, state, source, created_utc)
                VALUES ('op', 'user', 'SyncToTrackers', 'Succeeded', 'x', '2026-11-12T00:00:00.0000000+00:00')
                """);
        }

        var database = new AniDokiDatabase(path);

        Assert.That(database.IsAvailable, Is.True, database.Failure);
        Assert.That(SchemaVersion(database), Is.EqualTo(StorageMigrations.Latest));
        using var open = database.Open();
        using (var command = open.CreateCommand()) {
            command.CommandText = "SELECT kind, preview_of FROM operations";
            using var reader = command.ExecuteReader();
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetString(0), Is.EqualTo("SyncToTrackers"));
            Assert.That(reader.IsDBNull(1), Is.True);
        }
        using (var command = open.CreateCommand()) {
            command.CommandText = "SELECT COUNT(*) FROM preview_rows";
            Assert.That((long)command.ExecuteScalar()!, Is.Zero);
        }
    }

    [Test]
    public void VersionSixDatabaseKeepsItsOperationsAndGainsThePreviewSeqColumn() {
        string path = Path.Combine(_directory, "anidoki.db");
        CreateAtVersion(path, 6);
        using (var connection = Connect(path)) {
            Execute(connection, """
                INSERT INTO operations (id, user_id, kind, state, source, created_utc)
                VALUES ('op', 'user', 'SyncToTrackers', 'Succeeded', 'x', '2026-11-13T00:00:00.0000000+00:00')
                """);
        }

        var database = new AniDokiDatabase(path);

        Assert.That(database.IsAvailable, Is.True, database.Failure);
        Assert.That(SchemaVersion(database), Is.EqualTo(StorageMigrations.Latest));
        using var open = database.Open();
        using (var command = open.CreateCommand()) {
            command.CommandText = "SELECT COUNT(*) FROM operations";
            Assert.That((long)command.ExecuteScalar()!, Is.EqualTo(1));
        }
        using (var command = open.CreateCommand()) {
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('operation_actions') WHERE name = 'preview_seq'";
            Assert.That((long)command.ExecuteScalar()!, Is.EqualTo(1));
        }
    }

    [Test]
    public void VersionSevenDatabaseKeepsItsOperationsAndGainsTheCompletionLedger() {
        string path = Path.Combine(_directory, "anidoki.db");
        CreateAtVersion(path, 7);
        using (var connection = Connect(path)) {
            Execute(connection, """
                INSERT INTO operations (id, user_id, kind, state, source, created_utc)
                VALUES ('op', 'user', 'Playback', 'Succeeded', 'x', '2026-11-21T00:00:00.0000000+00:00')
                """);
        }

        var database = new AniDokiDatabase(path);

        Assert.That(database.IsAvailable, Is.True, database.Failure);
        Assert.That(SchemaVersion(database), Is.EqualTo(StorageMigrations.Latest));
        using var open = database.Open();
        using (var command = open.CreateCommand()) {
            command.CommandText = "SELECT COUNT(*) FROM operations";
            Assert.That((long)command.ExecuteScalar()!, Is.EqualTo(1));
        }
        using (var command = open.CreateCommand()) {
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('watch_completions_cycle', 'watch_completions_recent')";
            Assert.That((long)command.ExecuteScalar()!, Is.EqualTo(2));
        }
        using (var command = open.CreateCommand()) {
            command.CommandText = "SELECT min_reader FROM schema_compat";
            Assert.That((long)command.ExecuteScalar()!, Is.EqualTo(4));
        }
    }

    [Test]
    public void VersionEightDatabaseKeepsItsRowsAndGainsTheRetryQueue() {
        string path = Path.Combine(_directory, "anidoki.db");
        CreateAtVersion(path, 8);
        using (var connection = Connect(path)) {
            Execute(connection, """
                INSERT INTO operations (id, user_id, kind, state, source, created_utc)
                VALUES ('op', 'user', 'Playback', 'Failed', 'x', '2026-11-22T00:00:00.0000000+00:00')
                """);
            Execute(connection, """
                INSERT INTO operation_actions (operation_id, seq, provider, target_id, target_title, outcome, step, meaningful)
                VALUES ('op', 1, 'AniList', '500', 'Show', 'Failed', 'transient', 0)
                """);
            Execute(connection, "INSERT INTO watch_completions (id, user_id, item_id, cycle_key, trigger, completed_utc) VALUES ('c', 'user', 'item', 's', 'Stop', 'now')");
        }

        var database = new AniDokiDatabase(path);

        Assert.That(database.IsAvailable, Is.True, database.Failure);
        Assert.That(SchemaVersion(database), Is.EqualTo(StorageMigrations.Latest));
        using var open = database.Open();
        using (var command = open.CreateCommand()) {
            command.CommandText = "SELECT (SELECT COUNT(*) FROM operations) + (SELECT COUNT(*) FROM operation_actions) + (SELECT COUNT(*) FROM watch_completions)";
            Assert.That((long)command.ExecuteScalar()!, Is.EqualTo(3));
        }
        using (var command = open.CreateCommand()) {
            command.CommandText = "SELECT retry_attempt FROM operations WHERE id = 'op'";
            Assert.That(command.ExecuteScalar(), Is.EqualTo(DBNull.Value));
        }
        using (var command = open.CreateCommand()) {
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('retries_series', 'retries_due', 'operation_actions_meaningful')";
            Assert.That((long)command.ExecuteScalar()!, Is.EqualTo(3));
        }
        using (var command = open.CreateCommand()) {
            command.CommandText = "SELECT COUNT(*) FROM retries";
            Assert.That((long)command.ExecuteScalar()!, Is.Zero);
        }
    }

    [Test]
    public void MigrationNineLeavesTheMinimumReaderSoAVersionEightPluginCanStillWrite() {
        var database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));
        using var connection = database.Open();
        using (var command = connection.CreateCommand()) {
            command.CommandText = "SELECT min_reader FROM schema_compat";
            Assert.That((long)command.ExecuteScalar()!, Is.EqualTo(4));
        }

        // The statements 1.7.x and the version-8 plugin run name their columns, so the new column and table do not affect them.
        Assert.DoesNotThrow(() => Execute(connection, """
            INSERT INTO operations (id, user_id, kind, state, source, created_utc, preview_of)
            VALUES ('old', 'user', 'Playback', 'Queued', 'x', 'now', NULL)
            """));
    }

    [Test]
    public void VersionNineDatabaseKeepsItsOperationsAndGainsTheRetryLink() {
        string path = Path.Combine(_directory, "anidoki.db");
        CreateAtVersion(path, 9);
        using (var connection = Connect(path)) {
            Execute(connection, """
                INSERT INTO operations (id, user_id, kind, state, source, created_utc, retry_attempt)
                VALUES ('op', 'user', 'Retry', 'Succeeded', 'x', '2026-11-22T00:00:00.0000000+00:00', 1)
                """);
        }

        var database = new AniDokiDatabase(path);

        Assert.That(database.IsAvailable, Is.True, database.Failure);
        Assert.That(SchemaVersion(database), Is.EqualTo(StorageMigrations.Latest));
        using var open = database.Open();
        using var command = open.CreateCommand();
        command.CommandText = "SELECT retry_attempt, retry_of FROM operations WHERE id = 'op'";
        using var reader = command.ExecuteReader();
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetInt32(0), Is.EqualTo(1));
        Assert.That(reader.IsDBNull(1), Is.True);
    }

    /// <summary>Upgrading must not run old updates again, except the one the upgrade itself cut off.</summary>
    [Test]
    public void VersionElevenDatabaseTreatsItsReplayedUpdatesAndCountedWatchesAsDone() {
        string path = Path.Combine(_directory, "anidoki.db");
        CreateAtVersion(path, 11);
        using (var connection = Connect(path))
            Execute(connection, """
                INSERT INTO operations (id, user_id, kind, state, source, created_utc, started_utc) VALUES
                    ('replayed', 'u', 'Playback', 'Interrupted', 'x', 'now', 'now'), ('cut-off', 'u', 'Playback', 'Interrupted', 'x', 'now', 'now'), ('waiting', 'u', 'Playback', 'Queued', 'x', 'now', NULL);
                INSERT INTO watch_completions (id, user_id, item_id, cycle_key, trigger, completed_utc, operation_id, requeued) VALUES
                    ('a', 'u', 'i', '1', 'Stop', 'now', 'replayed', 1), ('b', 'u', 'i', '2', 'Stop', 'now', 'cut-off', 0), ('c', 'u', 'i', '3', 'Stop', 'now', 'waiting', 0);
                INSERT INTO watch_checkpoints (id, user_id, item_id, player, source, position_ticks, coverage, last_played_utc, state, revision) VALUES
                    ('w', 'u', 'i', '', '', 0, '{}', 'now', 'Finished', 1), ('p', 'u', 'i', '', '', 0, '{}', 'now', 'Partial', 1)
                """);

        var database = new AniDokiDatabase(path);

        Assert.That(database.IsAvailable, Is.True, database.Failure);
        using var open = database.Open();
        using var command = open.CreateCommand();
        command.CommandText = """
            SELECT (SELECT group_concat(id || requeued || (trackers IS NOT NULL), ' ') FROM (SELECT * FROM watch_completions ORDER BY id)),
                (SELECT group_concat(id || state, ' ') FROM (SELECT * FROM watch_checkpoints ORDER BY id)), (SELECT MAX(min_reader) FROM schema_compat)
            """;
        using var reader = command.ExecuteReader();
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetString(0), Is.EqualTo($"a{CompletionLedger.MaxReplays}0 b01 c00"), "only the update that had started may have reached a tracker");
        Assert.That(reader.GetString(1), Is.EqualTo("pPartial wClosed"));
        Assert.That(reader.GetInt32(2), Is.EqualTo(4), "only columns were added, so 2.5.0 can still use the database after a downgrade");
    }

    [Test]
    public void VersionTenDatabaseKeepsItsCompletionsAndGainsTheStoredWatches() {
        string path = Path.Combine(_directory, "anidoki.db");
        CreateAtVersion(path, 10);
        using (var connection = Connect(path))
            Execute(connection, "INSERT INTO watch_completions (id, user_id, item_id, cycle_key, trigger, completed_utc) VALUES ('a', 'u', 'i', 's', 'Stop', 'now')");

        var database = new AniDokiDatabase(path);

        Assert.That(database.IsAvailable, Is.True, database.Failure);
        Assert.That(SchemaVersion(database), Is.EqualTo(StorageMigrations.Latest));
        using var open = database.Open();
        using var command = open.CreateCommand();
        command.CommandText = "SELECT (SELECT COUNT(*) FROM watch_completions), (SELECT COUNT(*) FROM watch_checkpoints), (SELECT MAX(min_reader) FROM schema_compat)";
        using var reader = command.ExecuteReader();
        Assert.That(reader.Read(), Is.True);
        Assert.That((reader.GetInt32(0), reader.GetInt32(1)), Is.EqualTo((1, 0)));
        Assert.That(reader.GetInt32(2), Is.EqualTo(4), "2.5.0 can still use the database after a downgrade, because only a table was added");
    }

    [Test]
    public void OneTrackerAndSeasonHoldOneRetry() {
        var database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));
        using var connection = database.Open();
        const string row = "INSERT INTO retries (id, user_id, provider, source_item, series_key, trigger, attempt, due_utc, last_operation_id, last_step) VALUES";
        Execute(connection, $"{row} ('a', 'u', 'AniList', 'i', 's', 'Playback', 1, 'now', 'op', 'transient')");
        Execute(connection, $"{row} ('b', 'u', 'Kitsu', 'i', 's', 'Playback', 1, 'now', 'op', 'transient')");

        Assert.Throws<SqliteException>(() => Execute(connection, $"{row} ('c', 'u', 'AniList', 'j', 's', 'Playback', 1, 'now', 'op', 'transient')"));
    }

    [Test]
    public void OneWatchCycleHoldsOneCompletion() {
        var database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));
        using var connection = database.Open();
        Execute(connection, "INSERT INTO watch_completions (id, user_id, item_id, cycle_key, trigger, completed_utc) VALUES ('a', 'u', 'i', 's', 'Stop', 'now')");

        Assert.Throws<SqliteException>(() => Execute(connection,
            "INSERT INTO watch_completions (id, user_id, item_id, cycle_key, trigger, completed_utc) VALUES ('b', 'u', 'i', 's', 'Stop', 'now')"));
    }

    [Test]
    public void ForeignKeysAreEnforced() {
        var database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));

        using var connection = database.Open();
        var error = Assert.Throws<SqliteException>(() => Execute(connection, """
            INSERT INTO matches (id, source_key, provider, revision, updated_by, updated_utc)
            VALUES ('m', 'no-such-source', 'AniList', 1, 'admin', 'now')
            """));
        Assert.That(error!.Message, Does.Contain("FOREIGN KEY"));
    }

    [Test]
    public void DeletingAMatchCascadesToItsRangesAndExceptions() {
        var database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));
        using var connection = database.Open();
        Execute(connection, "INSERT INTO match_sources (source_key, kind, title, fingerprint, updated_utc) VALUES ('s', 'Season', 'Show', '{}', 'now')");
        Execute(connection, "INSERT INTO matches (id, source_key, provider, revision, updated_by, updated_utc) VALUES ('m', 's', 'AniList', 1, 'admin', 'now')");
        Execute(connection, "INSERT INTO match_ranges (match_id, seq, source_start, target_id, target_title, target_start) VALUES ('m', 0, 1, 500, 'Entry', 1)");
        Execute(connection, "INSERT INTO match_exceptions (match_id, source_episode, kind) VALUES ('m', 13, 'Ignore')");

        Execute(connection, "DELETE FROM matches WHERE id = 'm'");

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT COUNT(*) FROM match_ranges) + (SELECT COUNT(*) FROM match_exceptions)";
        Assert.That((long)command.ExecuteScalar()!, Is.Zero);
    }

    [Test]
    public void OneScopeHoldsOneMatchIncludingTheSharedOne() {
        var database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));
        using var connection = database.Open();
        Execute(connection, "INSERT INTO match_sources (source_key, kind, title, fingerprint, updated_utc) VALUES ('s', 'Season', 'Show', '{}', 'now')");
        Execute(connection, "INSERT INTO matches (id, source_key, provider, revision, updated_by, updated_utc) VALUES ('a', 's', 'AniList', 1, 'admin', 'now')");

        Assert.Throws<SqliteException>(() => Execute(connection, "INSERT INTO matches (id, source_key, provider, revision, updated_by, updated_utc) VALUES ('b', 's', 'AniList', 1, 'admin', 'now')"));
    }

    private static void Run(AniDokiDatabase database, params string[] statements) {
        using var connection = database.Open();
        foreach (string statement in statements)
            Execute(connection, statement);
    }

    private static SqliteConnection Connect(string path) {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql) {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Builds the database a plugin at this schema version left, with released migrations only.</summary>
    private static void CreateAtVersion(string path, int version) {
        using var connection = Connect(path);
        Execute(connection, "CREATE TABLE schema_version (version INTEGER NOT NULL)");
        foreach (var (number, sql) in StorageMigrations.All) {
            if (number > version)
                break;
            Execute(connection, sql);
            Execute(connection, $"INSERT INTO schema_version (version) VALUES ({number})");
        }
    }

    [Test]
    public void UnusablePathIsReportedUnavailable() {
        string file = Path.Combine(_directory, "not-a-directory");
        File.WriteAllText(file, "fixture");

        var database = new AniDokiDatabase(Path.Combine(file, "anidoki.db"));

        Assert.That(database.IsAvailable, Is.False);
        Assert.That(database.Failure, Does.Contain("could not be opened"));
    }

    [Test]
    public void DatabaseUsesWriteAheadLogging() {
        var database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));

        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode";
        Assert.That(command.ExecuteScalar(), Is.EqualTo("wal"));
    }

    [Test]
    public void SameDataPathSharesOneInstance() {
        Assert.That(AniDokiDatabase.ForDataPath(_directory), Is.SameAs(AniDokiDatabase.ForDataPath(_directory)));
        Assert.That(AniDokiDatabase.ForDataPath(_directory).FilePath, Is.EqualTo(Path.GetFullPath(Path.Combine(_directory, "AniDoki", "anidoki.db"))));
    }

    private static long SchemaVersion(AniDokiDatabase database) {
        using SqliteConnection connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT MAX(version) FROM schema_version";
        return (long)command.ExecuteScalar()!;
    }
}
