using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki_unit_tests.Logging;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Playback;

[TestFixture]
public class PlaybackSegmentReaderTests {
    private static readonly long Second = TimeSpan.TicksPerSecond;
    private static readonly MediaSegmentType[] Recognised =
        [MediaSegmentType.Intro, MediaSegmentType.Outro, MediaSegmentType.Recap, MediaSegmentType.Preview, MediaSegmentType.Commercial];

    private Mock<IMediaSegmentManager> _segments = null!;
    private Mock<ILibraryManager> _library = null!;
    private LibraryOptions _options = null!;
    private CapturedLogs _logs = null!;
    private Episode _episode = null!;
    private PlaybackSegmentReader _reader = null!;

    [SetUp]
    public void SetUp() {
        _segments = new Mock<IMediaSegmentManager>();
        _library = new Mock<ILibraryManager>();
        _options = new LibraryOptions();
        _logs = new CapturedLogs();
        _episode = new Episode { Id = Guid.NewGuid(), Name = "Episode 5", RunTimeTicks = 1440 * Second };
        _library.Setup(library => library.GetLibraryOptions(It.IsAny<BaseItem>())).Returns(_options);
        _reader = new PlaybackSegmentReader(_segments.Object, _library.Object, _logs.For<PlaybackSegmentReader>());
    }

    [TearDown]
    public void TearDown() => _logs.Dispose();

    private MediaSegmentDto Marker(MediaSegmentType type, long start, long end, Guid? item = null) =>
        new() { Id = Guid.NewGuid(), ItemId = item ?? _episode.Id, Type = type, StartTicks = start * Second, EndTicks = end * Second };

    private void Returns(params MediaSegmentDto[] markers) => _segments
        .Setup(manager => manager.GetSegmentsAsync(It.IsAny<BaseItem>(), It.IsAny<IEnumerable<MediaSegmentType>>(), It.IsAny<LibraryOptions>(), It.IsAny<bool>()))
        .ReturnsAsync(markers);

    private static TickRange[] Seconds(params (long Start, long End)[] ranges) =>
        ranges.Select(range => new TickRange(range.Start * Second, range.End * Second)).ToArray();

    [Test]
    public async Task JellyfinIsAskedForTheFiveTypesOfTheLibrarysEnabledProviders() {
        await _reader.ReadAsync(_episode);

        _segments.Verify(manager => manager.GetSegmentsAsync(_episode,
            It.Is<IEnumerable<MediaSegmentType>>(types => types.OrderBy(type => type).SequenceEqual(Recognised.OrderBy(type => type))), _options, true), Times.Once);
        _segments.VerifyNoOtherCalls();
    }

    [Test]
    public async Task OneProvidersMarkersAreRead() {
        Returns(Marker(MediaSegmentType.Recap, 0, 30), Marker(MediaSegmentType.Intro, 60, 150), Marker(MediaSegmentType.Outro, 1320, 1410),
            Marker(MediaSegmentType.Preview, 1410, 1440), Marker(MediaSegmentType.Commercial, 700, 730));

        PlaybackSegments read = await _reader.ReadAsync(_episode);

        Assert.That(read.Ranges.Ranges, Is.EqualTo(Seconds((0, 30), (60, 150), (700, 730), (1320, 1440))));
        Assert.That(read.Markers.Select(marker => marker.Type), Is.EquivalentTo(Recognised));
        Assert.That(read.Ignored, Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TwoProvidersThatDisagreeCoverEachSecondOnce(bool reversed) {
        MediaSegmentDto[] markers = [Marker(MediaSegmentType.Intro, 60, 150), Marker(MediaSegmentType.Intro, 65, 155)];
        Returns(reversed ? [.. markers.Reverse()] : markers);

        PlaybackSegments read = await _reader.ReadAsync(_episode);

        Assert.That(read.Ranges.Ranges, Is.EqualTo(Seconds((60, 155))));
        Assert.That(read.Ranges.Length, Is.EqualTo(95 * Second));
        Assert.That(read.Markers, Has.Count.EqualTo(2), "each marker stays known for the log");
    }

    [Test]
    public async Task TheSameStretchUnderTwoTypesCoversEachSecondOnce() {
        Returns(Marker(MediaSegmentType.Outro, 1300, 1400), Marker(MediaSegmentType.Preview, 1350, 1430), Marker(MediaSegmentType.Outro, 1300, 1400));

        Assert.That((await _reader.ReadAsync(_episode)).Ranges.Ranges, Is.EqualTo(Seconds((1300, 1430))));
    }

    [Test]
    public async Task NoMarkersIsNotAProblem() {
        Returns();

        PlaybackSegments read = await _reader.ReadAsync(_episode);

        Assert.That(read.Ranges.Length, Is.Zero);
        Assert.That(_logs.Entries.Where(entry => entry.Level > LogLevel.Debug), Is.Empty);
    }

    [Test]
    public async Task ADisabledProviderIsLeftToJellyfin() {
        _options.DisabledMediaSegmentProviders = ["SkipMe.db"];

        await _reader.ReadAsync(_episode);

        _segments.Verify(manager => manager.GetSegmentsAsync(_episode, It.IsAny<IEnumerable<MediaSegmentType>>(),
            It.Is<LibraryOptions>(options => options.DisabledMediaSegmentProviders.Contains("SkipMe.db")), true), Times.Once);
    }

    [Test]
    public async Task MarkersThatCannotBeRightAreIgnored() {
        Returns(Marker(MediaSegmentType.Unknown, 200, 300), Marker((MediaSegmentType)99, 200, 300), Marker(MediaSegmentType.Intro, 200, 300, Guid.NewGuid()),
            Marker(MediaSegmentType.Intro, 300, 300), Marker(MediaSegmentType.Intro, 400, 350), Marker(MediaSegmentType.Outro, 1440, 1500),
            Marker(MediaSegmentType.Intro, -90, 0), Marker(MediaSegmentType.Intro, 0, 1440), Marker(MediaSegmentType.Intro, 1, 1439), Marker(MediaSegmentType.Intro, 60, 150));

        PlaybackSegments read = await _reader.ReadAsync(_episode);

        Assert.That(read.Ranges.Ranges, Is.EqualTo(Seconds((60, 150))));
        Assert.That(read.Ignored, Is.EqualTo(9));
    }

    [Test]
    public async Task MarkersAreCutToTheEpisode() {
        Returns(Marker(MediaSegmentType.Recap, -10, 30), Marker(MediaSegmentType.Outro, 1400, 1500));

        Assert.That((await _reader.ReadAsync(_episode)).Ranges.Ranges, Is.EqualTo(Seconds((0, 30), (1400, 1440))));
    }

    [Test]
    public async Task WithoutARuntimeNothingIsAsked() {
        _episode.RunTimeTicks = null;

        Assert.That((await _reader.ReadAsync(_episode)).Ranges.Length, Is.Zero);

        _segments.VerifyNoOtherCalls();
    }

    [Test]
    public async Task AFailureMeansNoMarkersAndOneWarning() {
        _segments.Setup(manager => manager.GetSegmentsAsync(It.IsAny<BaseItem>(), It.IsAny<IEnumerable<MediaSegmentType>>(), It.IsAny<LibraryOptions>(), It.IsAny<bool>()))
            .ThrowsAsync(new InvalidOperationException("the database is locked"));

        PlaybackSegments read = await _reader.ReadAsync(_episode);

        Assert.That(read.Ranges.Length, Is.Zero);
        Assert.That(_logs.At(LogLevel.Warning), Is.EqualTo(new[] { "Could not read the skip markers of \"Episode 5\": the database is locked" }));
    }

    [Test]
    public async Task ACancelledLookupMeansNoMarkersAndNoWarning() {
        _segments.Setup(manager => manager.GetSegmentsAsync(It.IsAny<BaseItem>(), It.IsAny<IEnumerable<MediaSegmentType>>(), It.IsAny<LibraryOptions>(), It.IsAny<bool>()))
            .ThrowsAsync(new OperationCanceledException());

        Assert.That((await _reader.ReadAsync(_episode)).Ranges.Length, Is.Zero);
        Assert.That(_logs.Entries.Where(entry => entry.Level > LogLevel.Debug), Is.Empty);
    }

    [Test]
    public async Task AnotherVersionOfTheEpisodeHasItsOwnMarkersAndRuntime() {
        var version = new Episode { Id = Guid.NewGuid(), Name = "Episode 5 (extended)", RunTimeTicks = 1500 * Second };
        version.SetPrimaryVersionId(_episode.Id);
        _library.Setup(library => library.GetItemById(version.Id)).Returns(version);
        _segments.Setup(manager => manager.GetSegmentsAsync(version, It.IsAny<IEnumerable<MediaSegmentType>>(), It.IsAny<LibraryOptions>(), true))
            .ReturnsAsync([Marker(MediaSegmentType.Outro, 1450, 1600, version.Id)]);

        PlaybackSegments read = await _reader.ReadAsync(_episode, version.Id);

        Assert.That(read.Ranges.Ranges, Is.EqualTo(Seconds((1450, 1500))));
    }

    [Test]
    public async Task AVersionThatIsNotTheEpisodesFallsBackToTheEpisode() {
        var stranger = new Episode { Id = Guid.NewGuid(), Name = "Episode 9", RunTimeTicks = 1440 * Second };
        _library.Setup(library => library.GetItemById(stranger.Id)).Returns(stranger);
        Returns(Marker(MediaSegmentType.Intro, 60, 150));

        Assert.That((await _reader.ReadAsync(_episode, stranger.Id)).Ranges.Ranges, Is.EqualTo(Seconds((60, 150))));
        Assert.That((await _reader.ReadAsync(_episode, Guid.NewGuid())).Ranges.Ranges, Is.EqualTo(Seconds((60, 150))));
    }

    [Test]
    public async Task TheLogNamesEachMarker() {
        Returns(Marker(MediaSegmentType.Intro, 60, 150), Marker(MediaSegmentType.Intro, 65, 155), Marker(MediaSegmentType.Intro, 60, 150), Marker(MediaSegmentType.Unknown, 200, 300));
        Guid watch = Guid.NewGuid();

        await _reader.ReadAsync(_episode, watchId: watch);

        Assert.That(_logs.At(LogLevel.Debug), Is.EqualTo(new[] {
            "\"Episode 5\" has skip markers: intro 1:00–2:30, intro 1:05–2:35 (ignored 1 that cannot be used)"
        }), "one that two sources agree on is listed once");
        Assert.That(_logs.Entries.Single().Scope["LogLabel"], Is.EqualTo($"Playback {watch.ToString()[..8]}"));
    }
}
