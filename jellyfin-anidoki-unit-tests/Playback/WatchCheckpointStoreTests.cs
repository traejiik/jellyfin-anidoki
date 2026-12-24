using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki_unit_tests.Logging;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Operations.OperationTestSupport;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>What is kept of a watch in the database, and for how long (H8.5, D12, D14).</summary>
[TestFixture]
public class WatchCheckpointStoreTests {
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 20, 0, 0, TimeSpan.Zero);
    private string _directory = null!;
    private AniDokiDatabase _database = null!;
    private WatchCheckpointStore _store = null!;
    private CapturedLogs _logs = null!;
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _item = Guid.NewGuid();

    [SetUp]
    public void SetUp() {
        _directory = NewDirectory();
        _database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));
        _store = new WatchCheckpointStore(_database);
        _logs = new CapturedLogs();
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    private WatchCheckpoint Row(CheckpointState state = CheckpointState.Partial, long revision = 1, Guid? id = null, Guid? user = null, Guid? item = null,
        string player = "player", int minutes = 0, WatchCoverage? coverage = null) =>
        new(id ?? Guid.NewGuid(), user ?? _user, item ?? _item, player, "source", 1440, 481, coverage ?? new WatchCoverage(Ranges((0, 300), (400, 481)), Ranges((300, 400))),
            Start.AddMinutes(minutes), state, revision);

    private static TickRanges Ranges(params (long Start, long End)[] ranges) => TickRanges.Of(ranges.Select(range => new TickRange(range.Start, range.End)));

    private int Save(params WatchCheckpoint[] rows) => _store.Apply([.. rows.Select(row => new CheckpointChange.Save(row))]);

    private WatchCheckpointWriter Writer() => new(_store, _logs.For<WatchCheckpointWriter>());

    private void Run(string sql) {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Test]
    public void ARowComesBackAsItWasSaved([Values] CheckpointState state) {
        var row = Row(state);
        Save(row);

        var read = new WatchCheckpointStore(new AniDokiDatabase(_database.FilePath)).Load(_user, _item).Single();

        Assert.That(read with { Coverage = row.Coverage }, Is.EqualTo(row));
        Assert.That(read.Coverage.Watched.Ranges, Is.EqualTo(row.Coverage.Watched.Ranges));
        Assert.That(read.Coverage.Skipped.Ranges, Is.EqualTo(row.Coverage.Skipped.Ranges));
    }

    [Test]
    public void OnlyTheUsersOwnWatchesOfTheItemAreReadTheLastPlayedFirst() {
        var older = Row(minutes: 1);
        var newer = Row(minutes: 2);
        Save(newer, older, Row(user: Guid.NewGuid()), Row(item: Guid.NewGuid()));

        Assert.That(_store.Load(_user, _item).Select(row => row.Id), Is.EqualTo(new[] { newer.Id, older.Id }));
    }

    [Test]
    public void AnOlderSaveCannotReopenAClosedWatch() {
        var row = Row(revision: 4);
        Save(row);
        Save(row with { State = CheckpointState.Closed, Revision = 5 });
        Save(row);
        Save(row with { Revision = 5 });

        Assert.That(_store.Load(_user, _item).Single().State, Is.EqualTo(CheckpointState.Closed));
    }

    [Test]
    public void APlayerKeepsOnlyItsLatestClosedWatch() {
        var partial = Row(minutes: 3);
        var other = Row(CheckpointState.Closed, player: "other", minutes: 2);
        var latest = Row(CheckpointState.Closed, minutes: 1);
        Save(Row(CheckpointState.Closed), partial, other, latest);

        Assert.That(_store.Load(_user, _item).Select(row => row.Id), Is.EqualTo(new[] { partial.Id, other.Id, latest.Id }));
    }

    [TestCase("not json")]
    [TestCase("")]
    [TestCase("null")]
    [TestCase("{\"V\":2,\"W\":[0,1],\"S\":[]}")]
    [TestCase("{\"V\":1,\"W\":[0],\"S\":[]}")]
    [TestCase("{\"V\":1,\"W\":[5,5],\"S\":[]}")]
    [TestCase("{\"V\":1,\"W\":[-1,5],\"S\":[]}")]
    [TestCase("{\"V\":1,\"W\":[0,1]}")]
    public void ADamagedRowIsRemovedAndTheRestIsRead(string coverage) {
        var good = Row();
        var bad = Row(minutes: 1);
        Save(good, bad);
        Run($"UPDATE watch_checkpoints SET coverage = '{coverage}' WHERE id = '{bad.Id:D}'");

        Assert.That(_store.Load(_user, _item).Single().Id, Is.EqualTo(good.Id));
        Run($"UPDATE watch_checkpoints SET coverage = '{good.Coverage.Write()}'");
        Assert.That(_store.Load(_user, _item), Has.Count.EqualTo(1), "the damaged row is gone, not only passed over");
    }

    [TestCase("last_played_utc", "yesterday")]
    [TestCase("state", "Unknown")]
    [TestCase("state", "7")]
    [TestCase("id", "x")]
    public void ARowWithAnUnreadableColumnIsRemoved(string column, string value) {
        Save(Row());
        Run($"UPDATE watch_checkpoints SET {column} = '{value}'");

        Assert.That(_store.Load(_user, _item), Is.Empty);
        Assert.That(_store.Load(_user, _item), Is.Empty);
    }

    [Test]
    public void FiveHundredUnfinishedWatchesAreKeptAndTheOnePlayedLongestAgoGoesNext() {
        var rows = Enumerable.Range(0, WatchCheckpointStore.MaxPartialPerUser).Select(number => Row(item: Guid.NewGuid(), minutes: 10 + number)).ToArray();
        var theirs = Row(user: Guid.NewGuid());
        var pending = Row(CheckpointState.Finished, item: Guid.NewGuid());
        var closed = Row(CheckpointState.Closed, item: Guid.NewGuid());
        Assert.That(Save([.. rows, theirs, pending, closed]), Is.Zero, "exactly 500");

        Assert.That(Save(Row(minutes: 9999)), Is.EqualTo(1), "501");

        Assert.That(_store.Load(_user, rows[0].ItemId), Is.Empty, "the oldest");
        Assert.That(_store.Load(_user, rows[1].ItemId), Has.Count.EqualTo(1));
        Assert.That(_store.Load(theirs.UserId, _item), Has.Count.EqualTo(1), "another user's");
        Assert.That(_store.Load(_user, pending.ItemId), Has.Count.EqualTo(1), "older, but its completion is pending");
        Assert.That(_store.Load(_user, closed.ItemId), Has.Count.EqualTo(1));
    }

    [Test]
    public void UnplayingForgetsWhatIsUnfinishedAndKeepsWhatIsClosed() {
        var closed = Row(CheckpointState.Closed);
        var elsewhere = Row(item: Guid.NewGuid());
        Save(Row(), Row(CheckpointState.Finished), closed, elsewhere);

        _store.Apply([new CheckpointChange.ForgetUnfinished(_user, _item)]);

        Assert.That(_store.Load(_user, _item).Single().Id, Is.EqualTo(closed.Id));
        Assert.That(_store.Load(_user, elsewhere.ItemId), Has.Count.EqualTo(1));
    }

    [Test]
    public void DeletingAUserOrAnItemForgetsAllItsWatches() {
        Guid user = Guid.NewGuid(), item = Guid.NewGuid();
        Save(Row(), Row(user: user), Row(CheckpointState.Closed, user: user), Row(item: item), Row(CheckpointState.Closed, item: item));

        _store.Apply([new CheckpointChange.ForgetUser(user), new CheckpointChange.ForgetItem(item)]);

        Assert.That(_store.Load(user, _item), Is.Empty);
        Assert.That(_store.Load(_user, item), Is.Empty);
        Assert.That(_store.Load(_user, _item), Has.Count.EqualTo(1));
    }

    [Test]
    public void CoverageIsHeldToFiveHundredAndTwelvePartsLosingTheShortestSkipsFirst() {
        var watched = Ranges([.. Enumerable.Range(0, 400).Select(number => (number * 100L, number * 100L + 50))]);
        var skipped = Ranges([.. Enumerable.Range(0, 200).Select(number => (number * 100L + 50, number * 100L + 51 + number % 49))]);

        var trimmed = new WatchCoverage(watched, skipped).Trimmed();
        var few = new WatchCoverage(watched, TickRanges.Empty);

        Assert.That(trimmed.Watched, Is.SameAs(watched));
        Assert.That(trimmed.Skipped.Ranges, Has.Count.EqualTo(WatchCoverage.MaxRanges - 400));
        Assert.That(trimmed.Skipped.Ranges.Min(range => range.Length), Is.GreaterThanOrEqualTo(20));
        Assert.That(few.Trimmed(), Is.SameAs(few));
        Assert.That(new WatchCoverage(Ranges([.. Enumerable.Range(0, 600).Select(number => (number * 10L, number * 10L + 5))]), skipped).Trimmed().Watched.Ranges,
            Has.Count.EqualTo(WatchCoverage.MaxRanges));
    }

    [Test]
    public void TheDatabaseHoldsNoIdentifierOfTheClient() {
        Assert.That(PlaybackFingerprint.Player("session", "device"), Is.EqualTo(PlaybackFingerprint.Player("session", null)).And.Not.Contain("session"));
        Assert.That(PlaybackFingerprint.Player(null, null), Is.Empty);
        Assert.That(PlaybackFingerprint.Source(null, _item), Is.EqualTo(PlaybackFingerprint.Source(_item.ToString("D"), Guid.NewGuid())), "Jellyfin's own default");
        Assert.That(PlaybackFingerprint.Source("remote", _item), Is.Not.EqualTo(PlaybackFingerprint.Source(null, _item)));
    }

    // ---- The writer ----

    [Test]
    public async Task ChangesAreWrittenInOrderAndTheLatestSaveOfAWatchWins() {
        var writer = Writer();
        var row = Row();
        var other = Row(minutes: 1);
        writer.Add(new CheckpointChange.Save(row), new CheckpointChange.Save(other));
        writer.Add(new CheckpointChange.ForgetUnfinished(_user, _item));
        writer.Add(new CheckpointChange.Save(row with { Revision = 2, PositionTicks = 900 }));
        await writer.Flush();

        Assert.That(_store.Load(_user, _item).Single().PositionTicks, Is.EqualTo(900));
    }

    /// <summary>A database another process has locked costs nothing but time: the change is written once it is free.</summary>
    [Test]
    public async Task ALockedDatabaseIsTriedAgainAndNeverHoldsUpTheCaller() {
        var writer = Writer();
        var row = Row();
        using (var connection = _database.Open()) {
            using var transaction = connection.BeginTransaction(deferred: false);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM watch_checkpoints";
            command.ExecuteNonQuery();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            writer.Add(new CheckpointChange.Save(row));
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
            Assert.That(writer.Load(_user, _item), Is.Empty, "reading goes on meanwhile");
        }
        await writer.Flush();

        Assert.That(_store.Load(_user, _item), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AFailedWriteWaitsForTheNextOne() {
        var writer = Writer();
        Run("ALTER TABLE watch_checkpoints RENAME TO away");
        var first = Row();
        var second = Row(minutes: 1);
        writer.Add(new CheckpointChange.Save(first), new CheckpointChange.Save(second));
        await writer.Flush();
        Run("ALTER TABLE away RENAME TO watch_checkpoints");

        writer.Add(new CheckpointChange.Save(second with { PositionTicks = 900, Revision = 2 }));
        await writer.Flush();

        Assert.That(_store.Load(_user, _item).Select(row => (row.Id, row.PositionTicks)), Is.EqualTo(new[] { (second.Id, 900L), (first.Id, 481L) }));
        Assert.That(_logs.At(LogLevel.Debug), Has.Some.StartsWith("Could not save unfinished episodes: "));
    }

    [Test]
    public async Task WithoutADatabaseNothingIsReadOrKeptAndNothingThrows() {
        string file = Path.Combine(_directory, "file");
        File.WriteAllText(file, "fixture");
        var writer = new WatchCheckpointWriter(new WatchCheckpointStore(new AniDokiDatabase(Path.Combine(file, "anidoki.db"))), _logs.For<WatchCheckpointWriter>());

        writer.Add(new CheckpointChange.Save(Row()));
        await writer.Flush();

        Assert.That(writer.Load(_user, _item), Is.Empty);
        Assert.That(_logs.At(LogLevel.Warning), Is.Empty);
    }

    [Test]
    public async Task ManyThreadsCanSaveAtOnce() {
        var writer = Writer();
        var rows = Enumerable.Range(0, 40).Select(number => Row(minutes: number)).ToList();
        Parallel.For(0, 400, index => writer.Add(new CheckpointChange.Save(rows[index % 40] with { Revision = index + 1 })));
        await writer.Flush();

        Assert.That(_store.Load(_user, _item).Select(row => row.Id), Is.EquivalentTo(rows.Select(row => row.Id)));
    }

    [Test]
    public async Task ForgettingTheOldestIsLogged() {
        var writer = Writer();
        writer.Add([.. Enumerable.Range(0, WatchCheckpointStore.MaxPartialPerUser + 2).Select(number => new CheckpointChange.Save(Row(item: Guid.NewGuid(), minutes: number)))]);
        await writer.Flush();

        Assert.That(_logs.At(LogLevel.Debug).Single(), Does.StartWith("Forgot the 2 oldest unfinished episodes: more than "));
    }
}
