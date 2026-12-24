using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Storage;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki_unit_tests.Characterization;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Operations.OperationTestSupport;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>
/// Whole playbacks, from the player's reports to the trackers (H8.9). What a user would notice is counted on its own each time:
/// the updates started, what each tracker was sent, the lines in Sync History and the toasts. One can be wrong while the others
/// are right.
/// </summary>
public partial class TriggerCharacterizationTests {
    /// <param name="Operations">Playback updates started.</param>
    /// <param name="Writes">Writes sent to AniList, MyAnimeList and Kitsu, in that order.</param>
    /// <param name="History">Entries in the user's Sync History.</param>
    /// <param name="Updated">Tracker lines in them that say "updated".</param>
    /// <param name="Toasts">Toasts for the user, on any of the players.</param>
    private sealed record Seen(int Operations, string Writes, int History, int Updated, int Toasts) {
        public static readonly Seen Nothing = new(0, "0 0 0", 0, 0, 0);

        /// <summary>One update that every tracker took.</summary>
        public static readonly Seen Once = new(1, "1 1 1", 1, 3, 1);
    }

    private FakeTracker TrackerOf(User user, ApiName provider) => _ownTrackers.GetValueOrDefault((user.Id, provider)) ?? _harness.Tracker(provider);

    private HistoryEntry[] History(User user) =>
        [.. new HistoryReader(new AniDokiDatabase(Path.Combine(_directory, "anidoki.db")), TimeProvider.System).Read(user.Id, 0, HistoryReader.MaxEntries).Entries];

    private async Task<Seen> Result(User user, params string[] sessions) {
        await _runner.Drain();
        HistoryEntry[] history = History(user);
        return new Seen(Operations(user),
            string.Join(' ', TraceProviders.Select(provider => TrackerOf(user, provider).Writes.Count)),
            history.Length,
            history.Sum(entry => entry.Results.Count(line => line.Result == nameof(HistoryResultKind.Updated))),
            sessions.Sum(session => _notifications.Read(user.Id, session, _fromTheStart).Events.Length));
    }

    /// <summary>Where the toasts are read from. Taken before anything played, as a web page that is already open does.</summary>
    private string _fromTheStart = null!;

    /// <summary>One watches the episode while the other skips through it at the same time, each with their own trackers.</summary>
    [Test]
    public async Task TwoUsersAtOnceGetOnlyTheirOwnUpdate() {
        var viewer = await StartTrace(TraceProviders);
        var item = Seed(TraceItem.MidSeason, 1420);
        var skipper = AddUser(viewer, item);
        var watching = new Player(this, viewer, item, "viewer play", "tv").Start("17 05:00:00", 0);
        var skipping = new Player(this, skipper, item, "skipper play", "phone").Start("17 05:00:01", 0);

        for (int minute = 1; minute <= 23; minute++) {
            watching.PlayTo($"17 05:{minute:00}:00", minute * 60);
            skipping.Report($"17 05:{minute:00}:01", minute < 20 ? 30 : 1400);
        }
        watching.Stop("17 05:23:02");
        skipping.Stop("17 05:23:03");

        Assert.That(await Result(viewer, "tv", "phone"), Is.EqualTo(Seen.Once));
        Assert.That(await Result(skipper, "tv", "phone"), Is.EqualTo(Seen.Nothing));

        skipping.Start("17 06:00:00", 0).PlayTo("17 06:23:00", 1380).Stop("17 06:23:01");
        Assert.That(await Result(skipper, "tv", "phone"), Is.EqualTo(Seen.Once), "they watch it too");
        Assert.That(await Result(viewer, "tv", "phone"), Is.EqualTo(Seen.Once), "nothing more for the first");
    }

    private User AddUser(User like, BaseItem item) {
        var user = NewUser("second");
        UserConfig[] configs = _harness.Configuration.UserConfig!;
        UserConfig first = configs.Single(config => config.UserId == like.Id);
        _harness.Configuration.UserConfig = [.. configs, new UserConfig {
            UserId = user.Id,
            LibraryToCheck = [],
            PlanToWatchOnly = first.PlanToWatchOnly,
            RewatchCompleted = first.RewatchCompleted,
            TrackerThresholdPercent = first.TrackerThresholdPercent,
            UserApiAuth = first.UserApiAuth
        }];
        foreach (ApiName provider in TraceProviders) {
            var tracker = _ownTrackers[(user.Id, provider)] = new FakeTracker(provider);
            tracker.SearchResults.Add(tracker.Add(SyncHarness.Entry(500, "Fixture Show", 12, new MyListStatus { Status = Status.Watching, NumEpisodesWatched = 3, RewatchCount = 0 })));
        }
        return user;
    }

    /// <summary>
    /// The six-hour window that drops repeated marks must not swallow a real rewatch the same evening, and a look back at the
    /// opening minutes is not one.
    /// </summary>
    [Test]
    public async Task AFilmWatchedTwiceInOneEveningIsOneRewatch([Values(TrackerThreshold.PlayerExit, 80)] int percent) {
        var user = await StartTrace(TraceProviders);
        Threshold(user, percent);
        var player = new Player(this, user, Seed(TraceItem.Film, 1420), "first", "tv").Start("17 18:00:00", 0).PlayTo("17 18:23:00", 1380).Stop("17 18:23:01");
        Assert.That(await Result(user, "tv"), Is.EqualTo(Seen.Once));

        player.Under("peek").Start("17 18:30:00", 0).PlayTo("17 18:32:00", 120).Stop("17 18:32:01", completed: false);
        Assert.That(await Result(user, "tv"), Is.EqualTo(Seen.Once), "two minutes of it");

        player.Under("second").Start("17 19:00:00", 0).PlayTo("17 19:23:00", 1380).Stop("17 19:23:01");
        Assert.That(await Result(user, "tv"), Is.EqualTo(new Seen(2, "2 3 2", 2, 6, 2)), "MyAnimeList needs a second write to set the count");
        AssertFalseRewatches(1);
    }

    /// <summary>The client loses its play session for a while and gets it back, as a sleeping browser tab does.</summary>
    [Test]
    public async Task AWatchThatLosesItsPlaySessionAndGetsItBackIsOneWatch([Values(TrackerThreshold.PlayerExit, 80)] int percent, [Values] TraceItem kind) {
        var user = await StartTrace(TraceProviders);
        Threshold(user, percent);

        new Player(this, user, Seed(kind, 1420), "play", "web").Start("17 05:00:00", 0).PlayTo("17 05:07:00", 420)
            .Under(null).PlayTo("17 05:14:00", 840)
            .Under("play").PlayTo("17 05:23:00", 1380).Stop("17 05:23:01")
            .Under(null).Stop("17 05:23:01.030").Report("17 05:23:05", 1380, true).Stop("17 05:28:05");

        Assert.That(await Result(user, "web"), Is.EqualTo(Seen.Once));
        AssertFalseRewatches(0);
        Assert.That(Rejections(), Is.Zero);
    }

    /// <summary>
    /// Two segment plugins mark the opening differently, at 60–150 s and 65–155 s, and one jump leaves it and the scene after
    /// it. The opening's 95 s are forgiven once and the 175 s after it are charged once. Each jump may hide about 31 s of playing,
    /// so 170 s more come to 282 s, inside the 284 s allowed. 183 s more come to 295 s, so the episode counts 12 s later.
    /// </summary>
    [TestCase(170, 282, 1136)]
    [TestCase(183, 295, 1148)]
    public async Task AnOpeningMarkedTwiceIsForgivenOnceAndOtherSkipsAreCharged(int secondSkip, int charged, int countsAt) {
        Segments((MediaSegmentType.Intro, 60, 150), (MediaSegmentType.Intro, 65, 155));
        var user = await StartTrace(TraceProviders);
        var item = Seed(TraceItem.MidSeason, 1420);
        var player = new Player(this, user, item, "play", "phone").Start("17 05:00:00", 0).PlayTo("17 05:01:00", 60);
        // Read in the background: the clock here outruns it, a real player does not.
        await _watches.SegmentsOf(user.Id, item.Id, Guid.Parse(WatchId(_logs.At(LogLevel.Debug).First(line => line.Contains("is at 10 s", StringComparison.Ordinal)))))!;
        player.Report("17 05:01:00.500", 330).PlayTo("17 05:09:30", 840).Report("17 05:09:30.500", 840 + secondSkip)
            .PlayTo("17 05:12:00", 1100);
        for (int position = 1101; position < countsAt; position++)
            player.Report($"17 05:12:{position - 1100:00}", position);
        Assert.That(await Result(user, "phone"), Is.EqualTo(Seen.Nothing));

        player.Report($"17 05:12:{countsAt - 1100:00}", countsAt);
        Assert.That(await Result(user, "phone"), Is.EqualTo(Seen.Once));

        player.PlayTo("17 05:17:00", 1410).Stop("17 05:17:01");
        Assert.That(await Result(user, "phone"), Is.EqualTo(Seen.Once));
        Assert.That(StopLines().Single(), Does.Contain($"skipped {charged} s with 284 s allowed").And.Contain("recognised 95 s"));
    }

    private void Segments(params (MediaSegmentType Type, int Start, int End)[] segments) {
        var manager = new Mock<IMediaSegmentManager>();
        manager.Setup(m => m.GetSegmentsAsync(It.IsAny<BaseItem>(), It.IsAny<IEnumerable<MediaSegmentType>>(), It.IsAny<LibraryOptions>(), It.IsAny<bool>()))
            .ReturnsAsync((BaseItem item, IEnumerable<MediaSegmentType>? _, LibraryOptions _, bool _) => segments.Select(segment => new MediaSegmentDto {
                ItemId = item.Id,
                Type = segment.Type,
                StartTicks = segment.Start * Second,
                EndTicks = segment.End * Second
            }));
        _segments = new PlaybackSegmentReader(manager.Object, new Mock<ILibraryManager>().Object, NullLogger<PlaybackSegmentReader>.Instance);
    }

    /// <summary>
    /// The trackers cannot be reached when the episode counts, and Jellyfin restarts before the retry is due. The player goes on
    /// and stops; the retry then lands once on each tracker, in the same line of History.
    /// </summary>
    [Test]
    public async Task AnUpdateMadeOfflineLandsOnceAfterARestart([Values] TraceItem kind) {
        var user = await StartTrace(TraceProviders);
        var item = Seed(kind, 1420);
        _harness.Library.Library.Setup(library => library.GetItemById(item.Id)).Returns(item);
        await RestartWithRetries();
        foreach (ApiName provider in TraceProviders)
            _harness.Tracker(provider).ReadFailure = TrackerFailureKind.Transient;
        var player = new Player(this, user, item, "play", "web").Start("17 05:00:00", 0).PlayTo("17 05:19:00", 1140);
        Assert.That(await Result(user, "web"), Is.EqualTo(new Seen(1, "0 0 0", 1, 0, 1)));
        Assert.That(_notifications.Read(user.Id, "web", _fromTheStart).Events.Single().Outcomes.Select(outcome => outcome.Retrying), Is.All.True, "the toast says so");
        Assert.That(History(user).Single().Results.Select(line => line.Result), Is.All.EqualTo(nameof(HistoryResultKind.Retrying)));

        RetryQueue retries = await RestartWithRetries();
        player.Report("17 05:20:00", 1200).PlayTo("17 05:23:00", 1380).Stop("17 05:23:01").Stop("17 05:28:00");
        foreach (ApiName provider in TraceProviders)
            _harness.Tracker(provider).ReadFailure = null;
        var worker = new RetryWorker(retries, _runner, CompletionRequeueTests.Replay(_harness), _harness.Library.Library.Object, NullLogger<RetryWorker>.Instance);
        Assert.That(worker.RunDue(), Is.EqualTo(3));
        await _runner.Drain();
        Assert.That(worker.RunDue(), Is.Zero);

        Assert.That(await Result(user, "web"), Is.EqualTo(Seen.Once));
        AssertFalseRewatches(0);
    }

    /// <summary>Restarts with the retries a real server has, which the fixture's own runner does without.</summary>
    private async Task<RetryQueue> RestartWithRetries() {
        await _host!.StopAsync(CancellationToken.None);
        await _runner.Drain();
        _runner.Dispose();
        var database = new AniDokiDatabase(Path.Combine(_directory, "anidoki.db"));
        var retries = new RetryQueue(database, _clock, id => RetryWorker.SeriesKey(_harness.Library.Library.Object, id));
        _store = new OperationStore(database, TimeProvider.System);
        _runner = new OperationRunner(_store, NullLogger<OperationRunner>.Instance, retries);
        await Restart();
        return retries;
    }

    [Test]
    public async Task AWatchThatCountedWhileStorageWasDownShowsUpOnce([Values("operations", "watch_completions")] string table, [Values] TraceItem kind) {
        var (user, _, player) = await CountWhileRefused(table, kind);
        Assert.That(await Result(user, "phone"), Is.EqualTo(Seen.Nothing));
        Accept(_directory, table);

        player.Report("17 05:19:11", 1151);
        await Settled();
        player.PlayTo("17 05:23:00", 1380).Stop("17 05:23:01").Stop("17 05:23:01.030");

        Assert.That(await Result(user, "phone"), Is.EqualTo(Seen.Once));
        AssertFalseRewatches(0);
    }

    /// <summary>
    /// A tab left paused near the start while a television plays the whole item. Playing on in the tab afterwards is not a second
    /// watch, though what it plays would be enough for one.
    /// </summary>
    [Test]
    public async Task APausedTabAddsNothingOnceAnotherDeviceFinished([Values(TrackerThreshold.PlayerExit, 80)] int percent, [Values] TraceItem kind) {
        var user = await StartTrace(TraceProviders);
        Threshold(user, percent);
        var item = Seed(kind, 1420);
        var tab = new Player(this, user, item, "tab play", "web").Start("17 18:00:00", 0).PlayTo("17 18:01:40", 100).Report("17 18:01:41", 100, true);

        new Player(this, user, item, "tv play", "tv").Start("17 18:10:00", 0).PlayTo("17 18:33:00", 1380).Stop("17 18:33:01");
        Assert.That(await Result(user, "web", "tv"), Is.EqualTo(Seen.Once));

        tab.Report("17 18:40:00", 100, true).Report("17 18:50:00", 100).PlayTo("17 19:11:40", 1400).Stop("17 19:11:41");
        Assert.That(await Result(user, "web", "tv"), Is.EqualTo(Seen.Once));
        AssertFalseRewatches(0);
    }

    /// <summary>
    /// A laptop sleeps for a day with the item paused, which is finished on a tablet meanwhile. Awake again it has left the
    /// memory, so it is measured anew: idle stops, a restart and even playing on to the end are not a second watch.
    /// </summary>
    [Test]
    public async Task ASleepingTabAddsNothingOnceAnotherDeviceFinished([Values] TraceItem kind) {
        var user = await StartTrace(TraceProviders);
        var item = Seed(kind, 1420);
        var tab = new Player(this, user, item, null, "web").Start("19 01:45:00", 0).PlayTo("19 01:55:18", 618).Report("19 01:55:19", 618, true).Stop("19 02:25:00", completed: false);

        // The clock skips a day at once, but a server has long stored the watch by then.
        await _checkpoints.Flush();
        new Player(this, user, item, "tablet play", "tablet").Start("20 02:28:37", 618).PlayTo("20 02:41:37", 1398).Stop("20 02:41:38");
        Assert.That(await Result(user, "web", "tablet"), Is.EqualTo(Seen.Once));

        for (int hour = 3; hour < 12; hour++)
            tab.Report($"20 {hour:00}:00:00", 618, true).Stop($"20 {hour:00}:30:00");
        await Restart();
        tab.Report("20 21:01:00", 618, true).Stop("20 21:31:00").PlayTo("20 21:45:00", 1410).Stop("20 21:45:01");

        Assert.That(await Result(user, "web", "tablet"), Is.EqualTo(Seen.Once));
        AssertFalseRewatches(0);
    }

    /// <summary>The next episode's first reports, or its stop, still carry the place where the last one ended.</summary>
    [Test]
    public async Task APositionLeftFromTheEpisodeBeforeCountsForNothing([Values(TrackerThreshold.PlayerExit, 80)] int percent, [Values] bool atTheStop) {
        var user = await StartTrace(TraceProviders);
        Threshold(user, percent);
        var player = new Player(this, user, Seed(TraceItem.MidSeason, 1420), "play", "web");

        if (atTheStop)
            player.Start("17 05:00:00", 0).PlayTo("17 05:03:00", 180).StopAt("17 05:03:01", 1400, completed: true);
        else
            player.Start("17 05:00:00", 1400).Report("17 05:00:01", 1400).Report("17 05:00:02", 1).PlayTo("17 05:03:00", 180).Stop("17 05:03:01", completed: false);

        Assert.That(await Result(user, "web"), Is.EqualTo(Seen.Nothing));

        player.Under("again").Start("17 05:04:00", 180).PlayTo("17 05:24:00", 1380).Stop("17 05:24:01");
        Assert.That(await Result(user, "web"), Is.EqualTo(Seen.Once), "once it is really watched");
    }

    /// <summary>Jellyfin gives an item under five minutes no percentage, so its own played mark decides.</summary>
    [Test]
    public async Task AShortItemFollowsJellyfin([Values(TrackerThreshold.PlayerExit, 80)] int percent) {
        var user = await StartTrace(TraceProviders);
        Threshold(user, percent);
        var player = new Player(this, user, Seed(TraceItem.MidSeason, 240), "play", "web").Start("17 05:00:00", 0).PlayTo("17 05:01:00", 60).Stop("17 05:01:01", completed: false);
        Assert.That(await Result(user, "web"), Is.EqualTo(Seen.Nothing));

        player.Under("again").Start("17 05:02:00", 0).PlayTo("17 05:03:40", 100).Stop("17 05:03:41").Stop("17 05:03:42");
        Assert.That(await Result(user, "web"), Is.EqualTo(Seen.Once), "played, says Jellyfin, though 100 s of 240 s would not measure up");
    }

    /// <summary>
    /// A library the admin left out: its playback is not measured or stored, starts no update and is not in Sync History. The same
    /// film in a library that is on updates as usual.
    /// </summary>
    [Test]
    public async Task AnItemOutsideTheAnimeLibrariesReachesNoTracker([Values(AnimeLibraryMode.Off, AnimeLibraryMode.Dedicated)] AnimeLibraryMode mode) {
        var user = await StartTrace(TraceProviders);
        var film = Seed(TraceItem.Film, 1420);
        InLibrary(film, mode);

        bool off = mode == AnimeLibraryMode.Off;
        var player = new Player(this, user, film, "play", "web").Start("17 05:00:00", 0).PlayTo("17 05:10:00", 600);
        Assert.That(_watches.Count, Is.EqualTo(off ? 0 : 1));
        player.PlayTo("17 05:23:00", 1380).Stop("17 05:23:01").Stop("17 05:23:02");

        Assert.That(await Result(user, "web"), Is.EqualTo(off ? Seen.Nothing : Seen.Once));
        await _checkpoints.Flush();
        Assert.That(_checkpoints.Load(user.Id, film.Id), Has.Count.EqualTo(off ? 0 : 1));
        if (off) {
            Assert.That(_logs.Entries.Select(line => line.Message), Is.EqualTo(new[] {
                "Ignoring the playback of Fixture Movie, because it is not in an anime library or has no anime ID in a Mixed library"
            }), "one line for the whole playback");
        }
        Assert.That(TraceProviders.Select(provider => _harness.Tracker(provider).Reads.Count == 0), Is.All.EqualTo(off));
    }

    /// <summary>The admin turns the library on during the film. What was played before that is Jellyfin's saved position.</summary>
    [Test]
    public async Task ALibraryTurnedOnDuringPlaybackIsMeasuredFromThen() {
        var user = await StartTrace(TraceProviders);
        var film = Seed(TraceItem.Film, 1420);
        var films = InLibrary(film, AnimeLibraryMode.Off);
        var player = new Player(this, user, film, "play", "web").Start("17 05:00:00", 0).PlayTo("17 05:05:00", 300);

        _harness.Configuration.AnimeLibraries = [new AnimeLibrary { LibraryId = films, Mode = AnimeLibraryMode.Dedicated }];
        Saved(user, film, 300);
        player.PlayTo("17 05:23:00", 1380).Stop("17 05:23:01");

        Assert.That(await Result(user, "web"), Is.EqualTo(Seen.Once));
    }

    /// <summary>When the libraries cannot be read, the playback is measured, and the update checks again.</summary>
    [Test]
    public async Task PlaybackIsMeasuredWhenTheLibrariesCannotBeRead() {
        var user = await StartTrace(TraceProviders);
        var film = Seed(TraceItem.Film, 1420);
        InLibrary(film, AnimeLibraryMode.Dedicated);
        _harness.Library.Library.Setup(library => library.GetVirtualFolders()).Throws(new IOException("fixture"));

        var player = new Player(this, user, film, "play", "web").Start("17 05:00:00", 0).PlayTo("17 05:05:00", 300);

        Assert.That(_watches.Count, Is.EqualTo(1));
        InLibrary(film, AnimeLibraryMode.Dedicated);
        player.PlayTo("17 05:23:00", 1380).Stop("17 05:23:01");
        Assert.That(await Result(user, "web"), Is.EqualTo(Seen.Once));
    }

    /// <summary>Puts the item in a library of its own with this mode, and returns the library.</summary>
    private Guid InLibrary(BaseItem item, AnimeLibraryMode mode) {
        // Jellyfin takes the folder right under its root as the library's.
        var root = new AggregateFolder { Id = Guid.NewGuid() };
        var folder = new Folder { Id = Guid.NewGuid(), Path = "/media/films", ParentId = root.Id };
        item.ParentId = folder.Id;
        _harness.Library.Library.Setup(library => library.GetItemById(folder.Id)).Returns(folder);
        _harness.Library.Library.Setup(library => library.GetItemById(root.Id)).Returns(root);
        var films = Guid.NewGuid();
        _harness.Library.Library.Setup(library => library.GetVirtualFolders()).Returns([new VirtualFolderInfo { ItemId = films.ToString(), Name = "Films", Locations = [folder.Path] }]);
        _harness.Configuration.AnimeLibraries = [new AnimeLibrary { LibraryId = films, Mode = mode }];
        return films;
    }
}
