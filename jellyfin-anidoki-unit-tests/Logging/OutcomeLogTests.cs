using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki;
using jellyfin_anidoki.Execution;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Planning;
using jellyfin_anidoki.Resolution;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki.Trackers.Simkl;
using jellyfin_anidoki_unit_tests.Characterization;
using jellyfin_anidoki_unit_tests.Trackers;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Operations.OperationTestSupport;
using static jellyfin_anidoki_unit_tests.Trackers.TrackerTestSupport;

namespace jellyfin_anidoki_unit_tests.Logging;

/// <summary>The Information lines an admin reads at the default level: one per outcome, and what each says.</summary>
[TestFixture, NonParallelizable]
public class OutcomeLogTests {
    private string _directory = null!;
    private CapturedLogs _logs = null!;

    [SetUp]
    public void SetUp() {
        _directory = NewDirectory();
        _logs = new CapturedLogs();
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    [Test]
    public async Task AWriteLogsOneOutcomeLineLedByTheProvider() {
        var (adapter, fake) = Adapter(ApiName.AniList);
        fake.Add(SyncHarness.Entry(500, "Fixture Show", 12, new MyListStatus { Status = Status.Watching, NumEpisodesWatched = 3 }));
        var played = new Resolved(new ResolvedTarget(Ref(ApiName.AniList), 5, TargetRole.Played, "Fixture Show"), ResolvedBy.Ids, []);

        await new Executor(adapter, new PlanRules(false, false), PlanPolicy.Automatic, new PlaybackOutcomeCollector(), new FixedTime(Now),
            _logs.CreateLogger("test")).Execute(played, CancellationToken.None);

        LogEntry outcome = _logs.Entries.Single(entry => entry.Level == LogLevel.Information);
        Assert.That(outcome.Message, Is.EqualTo("(AniList) Updated \"Fixture Show\" to episode 5, watching"));
        Assert.That(_logs.At(LogLevel.Debug), Is.EqualTo(new[] { "(AniList) Will set \"Fixture Show\" to episode 5, watching" }));
        Assert.That(outcome.Properties["Provider"], Is.EqualTo(ApiName.AniList));
        Assert.That(_logs.Entries.Where(entry => entry.Level >= LogLevel.Warning), Is.Empty);
    }

    [Test]
    public async Task AnOperationLogsHowItFinished() {
        var store = new OperationStore(new AniDokiDatabase(Path.Combine(_directory, "anidoki.db")), TimeProvider.System);
        using var runner = new OperationRunner(store, _logs.For<OperationRunner>());

        var handle = runner.Enqueue(Guid.NewGuid(), OperationKind.Playback, "Fixture Show · episode 5", operation => {
            operation.Record(Outcome(OutcomeKind.Confirmed, true));
            return Task.CompletedTask;
        })!;
        await handle.Completion;

        LogEntry finished = _logs.Entries.Single(entry => entry.Level == LogLevel.Information);
        Assert.That(finished.Message, Does.Match("^Finished \"Fixture Show\" episode 5: 1 tracker updated in 0\\.[0-9] s$"));
        Assert.That(finished.Category, Is.EqualTo(typeof(OperationRunner).FullName));
    }

    [Test]
    public async Task AnUpdateSaysWhatStartedIt() {
        var store = new OperationStore(new AniDokiDatabase(Path.Combine(_directory, "anidoki.db")), TimeProvider.System);
        using var runner = new OperationRunner(store, _logs.For<OperationRunner>());
        Guid user = Guid.NewGuid();

        var admission = (OperationRunner.Admission.Started)runner.EnqueueOnce(user, OperationKind.Playback, "FLCL · episode 4", _ => Task.CompletedTask,
            (_, _, _) => true, origin: "Playback 2cf8caf9");
        await admission.Handle.Completion;

        Assert.That(_logs.Entries.Select(entry => entry.Message), Is.EqualTo(new[] {
            $"Updating trackers for \"FLCL\" episode 4, from Playback 2cf8caf9 (ID {admission.Handle.OperationId}, user {user})",
            "Finished \"FLCL\" episode 4: nothing to update"
        }));
    }

    private static readonly EntryChange ToFour = new(4, TrackerStatus.Watching);

    private static EntryState Listed(int progress, bool rewatching = false) =>
        new(Ref(ApiName.Kitsu), 6, new ListState(rewatching ? TrackerStatus.Completed : TrackerStatus.Watching, progress, rewatching, 0), Now);

    private static OutcomeDetail Going(EntryState? against, EntryChange? change = null) => new(null, 4, 4, null, null, change, against);

    private static ProviderWriteOutcome Kitsu(OutcomeKind kind, string step, string reason = "", int? progress = null, Status? status = null) =>
        new(ApiName.Kitsu, "7", "FLCL", kind, progress, status, false, step, kind == OutcomeKind.Confirmed, reason);

    private static object[][] Outcomes() => [
        [Kitsu(OutcomeKind.Confirmed, "progress", progress: 4, status: Status.Watching), Going(Listed(3, true), ToFour with { Rewatch = RewatchTransition.Continue }), LogLevel.Information, "(Kitsu) Updated \"FLCL\" to episode 4, rewatching"],
        [Kitsu(OutcomeKind.Confirmed, "rewatch-count", progress: 6, status: Status.Completed), Going(Listed(5, true), new EntryChange(6, TrackerStatus.Completed, RewatchTransition.Finish)), LogLevel.Information, "(Kitsu) Updated \"FLCL\" to episode 6, completed again"],
        [Kitsu(OutcomeKind.NoChange, "already-watched"), Going(Listed(4)), LogLevel.Information, "(Kitsu) \"FLCL\" is already at episode 4"],
        [Kitsu(OutcomeKind.NoChange, "manual-forward-only"), Going(Listed(6)), LogLevel.Information, "(Kitsu) \"FLCL\" is already further, at episode 6"],
        [Kitsu(OutcomeKind.NoChange, "manual-sync-rewatch"), Going(Listed(2, true)), LogLevel.Information, "(Kitsu) \"FLCL\" is already being rewatched, at episode 2"],
        [Kitsu(OutcomeKind.Skipped, "rewatch-disabled"), Going(Listed(6)), LogLevel.Information, "(Kitsu) Skipped \"FLCL\": already completed, and rewatches are off"],
        [Kitsu(OutcomeKind.Skipped, "plan-to-watch-only"), Going(Listed(1)), LogLevel.Information, "(Kitsu) Skipped \"FLCL\": not in Plan to watch, and only those titles are updated"],
        [Kitsu(OutcomeKind.Skipped, "plan-to-watch-only"), Going(Listed(1) with { List = null }), LogLevel.Information, "(Kitsu) Skipped \"FLCL\": not on the list, and adding new titles is off"],
        [Kitsu(OutcomeKind.Skipped, "preview-stale"), Going(null), LogLevel.Information, "(Kitsu) Skipped \"FLCL\": changed since the preview"],
        [Kitsu(OutcomeKind.Failed, "transient"), Going(Listed(3), ToFour), LogLevel.Warning, "(Kitsu) Could not update \"FLCL\" to episode 4: Kitsu did not answer"],
        [Kitsu(OutcomeKind.Failed, "unauthorized"), Going(Listed(3), ToFour), LogLevel.Warning, "(Kitsu) Could not update \"FLCL\" to episode 4: sign-in expired, link the account again"],
        [Kitsu(OutcomeKind.Unconfirmed, "progress"), Going(Listed(3), ToFour), LogLevel.Warning, "(Kitsu) Sent \"FLCL\" to episode 4, but Kitsu did not confirm it"],
        [Kitsu(OutcomeKind.Unresolved, "resolve", "no-title-match"), Going(null), LogLevel.Warning, "(Kitsu) Could not update \"FLCL\" to episode 4: no match found"],
        [Kitsu(OutcomeKind.Unresolved, "resolve", "no-ids") with { TargetTitle = "" }, Going(null), LogLevel.Warning, "(Kitsu) Could not update \"entry 7\" to episode 4: no anime ID, and Mixed libraries are not searched by title"]
    ];

    [TestCaseSource(nameof(Outcomes))]
    public void AnOutcomeSaysWhatHappenedInWords(object outcome, object detail, LogLevel level, string line) {
        OutcomeLog.Write(_logs.CreateLogger("test"), (ProviderWriteOutcome)outcome, (OutcomeDetail)detail);

        Assert.That(_logs.Entries.Select(entry => (entry.Level, entry.Message)), Is.EqualTo(new[] { (level, line) }));
    }

    [TestCase(OperationKind.SyncToTrackers, "AniList", "the sync to trackers (AniList)")]
    [TestCase(OperationKind.Edit, "FLCL", "the edit of \"FLCL\"")]
    [TestCase(OperationKind.Retry, "FLCL · episode 4", "\"FLCL\" episode 4")]
    public void AnOperationIsNamedForWhatItDoes(OperationKind kind, string source, string expected) =>
        Assert.That(OperationLogText.Work(kind, source), Is.EqualTo(expected));

    [Test]
    public void AResultCountsTrackersForOneUpdateAndEntriesForASync() {
        ProviderWriteOutcome done = Kitsu(OutcomeKind.Confirmed, "progress");
        ProviderWriteOutcome[] outcomes = [done, done with { Provider = ApiName.AniList }, done with { Provider = ApiName.AniList }, Kitsu(OutcomeKind.Failed, "transient") with { Provider = ApiName.Mal }];

        Assert.That(OperationLogText.Result(OperationKind.Playback, outcomes, null), Is.EqualTo("2 trackers updated, 1 failed (Mal)"));
        Assert.That(OperationLogText.Result(OperationKind.SyncToTrackers, outcomes, null), Is.EqualTo("3 updated, 1 failed"));
        Assert.That(OperationLogText.Result(OperationKind.Playback, [Kitsu(OutcomeKind.NoChange, "already-watched")], null), Is.EqualTo("nothing to update"));
        Assert.That(OperationLogText.Result(OperationKind.PreviewToTrackers, [], null), Is.Null);
    }

    [Test]
    public async Task AnOperationThatThrowsLogsTheException() {
        var store = new OperationStore(new AniDokiDatabase(Path.Combine(_directory, "anidoki.db")), TimeProvider.System);
        using var runner = new OperationRunner(store, _logs.For<OperationRunner>());
        var failure = new InvalidOperationException("boom");

        var handle = runner.Enqueue(Guid.NewGuid(), OperationKind.Playback, "Fixture Show · episode 5", _ => throw failure)!;
        await handle.Completion;

        LogEntry stopped = _logs.Entries.Single(entry => entry.Level == LogLevel.Error);
        Assert.That(stopped.Exception, Is.SameAs(failure));
        Assert.That(stopped.Message, Is.EqualTo("Stopped unexpectedly during \"Fixture Show\" episode 5"));
    }

    [Test]
    public async Task ASyncFromTrackersLogsOneLinePerOutcomeAndNoErrors() {
        using var harness = new InboundHarness();
        harness.Map(7001, 9001, "1");
        harness.Ids("anilist", 1001, 7001);
        harness.Series("Alpha", 1001, (1, 4));
        // A library series with no AniList or AniDB ID, and a tracker entry ARM does not know: both are expected skips.
        harness.Series("No IDs", 1002, (1, 2)).ProviderIds.Clear();
        harness.Entry(1001, "Alpha", Status.Completed, 4, "2026-01-02");
        harness.Entry(1099, "Unknown", Status.Completed, 12);
        var operations = new OperationStore(Plugin.Instance!.Database, TimeProvider.System);
        Guid id = Guid.NewGuid();
        operations.Create(id, harness.UserId, OperationKind.SyncFromTrackers, "x");
        var context = new OperationContext(id, harness.UserId, operations, _logs.CreateLogger("operation"), default);

        await harness.NewSync(loggers: _logs).SyncFromProvider(harness.UserId.ToString(), context);

        Assert.That(_logs.At(LogLevel.Information), Is.EqualTo(new[] {
            "(AniList) Unknown maps to no Jellyfin season; no AniDB ID is known for tracker entry 1099",
            $"(AniList) Marked 4 episodes of Alpha season 1 as played for user {harness.UserId}"
        }));
        Assert.That(_logs.At(LogLevel.Warning), Is.Empty);
        Assert.That(_logs.At(LogLevel.Error), Is.Empty);
    }
}
