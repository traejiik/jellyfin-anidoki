using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki_unit_tests.Operations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Playback;

/// <summary>When a watch asks Jellyfin for its item's segments (H8.3). They change no credit yet.</summary>
[TestFixture]
public class WatchSegmentLookupTests {
    private static readonly long Second = TimeSpan.TicksPerSecond;
    private MutableTime _clock = null!;
    private Mock<IMediaSegmentManager> _segments = null!;
    private Mock<ILibraryManager> _library = null!;
    private WatchTracker _tracker = null!;
    private User _user = null!;
    private Episode _episode = null!;
    private List<Guid> _asked = null!;

    [SetUp]
    public void SetUp() {
        _clock = new MutableTime(new DateTimeOffset(2026, 12, 22, 20, 0, 0, TimeSpan.Zero));
        _segments = new Mock<IMediaSegmentManager>();
        _library = new Mock<ILibraryManager>();
        _user = new User("viewer", "authentication", "password-reset") { Id = Guid.NewGuid() };
        _episode = new Episode { Id = Guid.NewGuid(), Name = "Episode 5", RunTimeTicks = 1440 * Second };
        _asked = [];
        Answer(item => [new MediaSegmentDto { ItemId = item.Id, Type = MediaSegmentType.Intro, StartTicks = 60 * Second, EndTicks = 150 * Second }]);
        _tracker = WatchTrackerTests.Tracker(_clock, new Mock<IUserDataManager>(),
            segments: new PlaybackSegmentReader(_segments.Object, _library.Object, NullLogger<PlaybackSegmentReader>.Instance));
    }

    private void Answer(Func<BaseItem, IEnumerable<MediaSegmentDto>> answer) => _segments
        .Setup(manager => manager.GetSegmentsAsync(It.IsAny<BaseItem>(), It.IsAny<IEnumerable<MediaSegmentType>>(), It.IsAny<LibraryOptions>(), It.IsAny<bool>()))
        .Returns((BaseItem item, IEnumerable<MediaSegmentType> _, LibraryOptions _, bool _) => {
            lock (_asked)
                _asked.Add(item.Id);
            return Task.FromResult(answer(item));
        });

    private PlaybackDecision See(PlaybackEventKind kind, long seconds, string play = "p1", string? source = null, BaseItem? item = null, int? percent = null, bool paused = false) {
        _clock.Now = _clock.Now.AddSeconds(10);
        return _tracker.Observe(_user, item ?? _episode, new PlaybackObservation(kind, play, "s1", "d1", source, seconds * Second, paused), percent);
    }

    /// <summary>Waits for the watch's lookup, then says how often Jellyfin was asked in all.</summary>
    private async Task<int> Asked(PlaybackDecision decision) {
        await (_tracker.SegmentsOf(_user.Id, _episode.Id, decision.WatchId) ?? Task.FromResult(PlaybackSegments.None)).WaitAsync(TimeSpan.FromSeconds(10));
        lock (_asked)
            return _asked.Count;
    }

    [Test]
    public async Task AWatchAsksOnceHoweverManyReportsItGets() {
        PlaybackDecision decision = See(PlaybackEventKind.Start, 0);
        for (int second = 10; second <= 300; second += 10)
            decision = See(PlaybackEventKind.Progress, second, source: _episode.Id.ToString("N"));

        Assert.That(await Asked(decision), Is.EqualTo(1));
        Assert.That((await _tracker.SegmentsOf(_user.Id, _episode.Id, decision.WatchId)!).Ranges.Length, Is.EqualTo(90 * Second));
    }

    [Test]
    public async Task ASlowLookupNeverHoldsUpAReport() {
        using var release = new ManualResetEventSlim();
        Answer(_ => {
            release.Wait(TimeSpan.FromSeconds(10));
            return [];
        });

        Task<PlaybackDecision> reports = Task.Run(() => {
            See(PlaybackEventKind.Start, 0);
            return See(PlaybackEventKind.Progress, 10);
        });
        bool returned = await Task.WhenAny(reports, Task.Delay(TimeSpan.FromSeconds(5))) == reports;
        release.Set();

        Assert.That(returned, Is.True);
        Assert.That(await Asked(await reports), Is.EqualTo(1));
    }

    private void Leave(long seconds, string play = "p1") =>
        _tracker.Stop(_user, _episode, new PlaybackObservation(PlaybackEventKind.Stop, play, "s1", "d1", PositionTicks: seconds * Second));

    [Test]
    public async Task ANewPlaybackAsksForItself() {
        See(PlaybackEventKind.Start, 0);
        PlaybackDecision first = See(PlaybackEventKind.Progress, 10);
        await Asked(first);
        Leave(10);

        PlaybackDecision next = See(PlaybackEventKind.Start, 10, "p2");

        Assert.That(next.WatchId, Is.Not.EqualTo(first.WatchId));
        Assert.That(await Asked(next), Is.EqualTo(2));
    }

    [TestCase(PlaybackEventKind.Start, "p1")]
    [TestCase(PlaybackEventKind.Progress, "p2")]
    public async Task AWatchThatResumesAfterAStopAsksOnceMore(PlaybackEventKind kind, string play) {
        See(PlaybackEventKind.Start, 0);
        PlaybackDecision first = See(PlaybackEventKind.Progress, 10);
        await Asked(first);
        Leave(10);

        PlaybackDecision resumed = See(kind, 12, play);

        Assert.That(resumed.WatchId, Is.EqualTo(first.WatchId));
        Assert.That(await Asked(resumed), Is.EqualTo(2));
        Assert.That(await Asked(See(PlaybackEventKind.Progress, 20, play)), Is.EqualTo(2));
    }

    [Test]
    public async Task APlaySessionThatChangesDuringPlaybackAsksForNothingNew() {
        PlaybackDecision first = See(PlaybackEventKind.Start, 0);
        await Asked(first);

        PlaybackDecision changed = See(PlaybackEventKind.Progress, 10, "p2");

        Assert.That(changed.WatchId, Is.EqualTo(first.WatchId));
        Assert.That(await Asked(changed), Is.EqualTo(1));
    }

    [Test]
    public async Task AnotherVersionAsksForItsOwnMarkers() {
        var version = new Episode { Id = Guid.NewGuid(), RunTimeTicks = 1500 * Second };
        version.SetPrimaryVersionId(_episode.Id);
        _library.Setup(library => library.GetItemById(version.Id)).Returns(version);
        await Asked(See(PlaybackEventKind.Start, 0, source: _episode.Id.ToString("N")));

        PlaybackDecision switched = See(PlaybackEventKind.Progress, 10, source: version.Id.ToString("N"));

        Assert.That(await Asked(switched), Is.EqualTo(2));
        Assert.That(_asked, Is.EqualTo(new[] { _episode.Id, version.Id }));
    }

    [Test]
    public async Task ARuntimeThatArrivesLateStartsTheLookupThen() {
        _episode.RunTimeTicks = null;
        Assert.That(await Asked(See(PlaybackEventKind.Start, 0)), Is.Zero);

        _episode.RunTimeTicks = 1440 * Second;

        Assert.That(await Asked(See(PlaybackEventKind.Progress, 10)), Is.EqualTo(1));
    }

    [Test]
    public async Task AFinishedWatchAsksNoMore() {
        See(PlaybackEventKind.Start, 0);
        PlaybackDecision decision = See(PlaybackEventKind.Progress, 10);
        for (int second = 20; second <= 1200; second += 10)
            decision = See(PlaybackEventKind.Progress, second, percent: 80);
        Assert.That(await Asked(decision), Is.EqualTo(1));

        PlaybackDecision after = See(PlaybackEventKind.Progress, 1200, "p2", paused: true);

        Assert.That(after.WatchId, Is.EqualTo(decision.WatchId));
        Assert.That(await Asked(after), Is.EqualTo(1));
    }

    [Test]
    public void MusicAsksForNothing() {
        var song = new Audio { Id = Guid.NewGuid(), RunTimeTicks = 200 * Second };

        PlaybackDecision decision = See(PlaybackEventKind.Start, 0, item: song);

        Assert.That(_tracker.SegmentsOf(_user.Id, song.Id, decision.WatchId), Is.Null);
    }

    [Test]
    public async Task MarkersChangeNoCreditYet() {
        See(PlaybackEventKind.Start, 0);
        await Asked(See(PlaybackEventKind.Progress, 10));

        PlaybackDecision jumped = See(PlaybackEventKind.Progress, 400);

        Assert.That(jumped.RecognisedTicks, Is.Zero);
        Assert.That(jumped.SkippedTicks, Is.GreaterThan(300 * Second));
    }
}
