using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using jellyfin_anidoki.Matching;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Progress;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki_unit_tests.Logging;
using jellyfin_anidoki_unit_tests.Operations;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using static jellyfin_anidoki_unit_tests.Matching.MatchTestSupport;

namespace jellyfin_anidoki_unit_tests.Progress;

/// <summary>Each season's episodes with a played flag; marking sets it and is recorded.</summary>
internal sealed class FakePlayedEpisodes : IPlayedEpisodes {
    private readonly Dictionary<string, List<LibraryEpisode>> _seasons = new();

    public List<(string SourceKey, int[] Episodes, bool MarksSeason)> Marks { get; } = new();
    public List<(Guid Item, bool Played)> Saves { get; } = new();

    public bool SaveEpisode(Guid userId, LibraryEpisode expected, bool played, System.Threading.CancellationToken cancellationToken) {
        var season = _seasons.Values.Single(episodes => episodes.Any(episode => episode.Item.Id == expected.Item.Id));
        int index = season.IndexOf(expected);
        if (index < 0)
            return false;
        season[index] = expected with { Played = played, LastPlayedDate = null };
        Saves.Add((expected.Item.Id, played));
        return true;
    }

    public void FinishUnplay(Guid userId, BaseItem item) { }

    public void Season(LibrarySource source, int count, int[]? played = null, int[]? ignored = null) =>
        _seasons[source.Info.SourceKey] = Enumerable.Range(1, count)
            .Select(number => new LibraryEpisode(number, new Episode { Id = Guid.NewGuid(), IndexNumber = number }, played?.Contains(number) == true,
                ignored?.Contains(number) == true))
            .ToList();

    public void Change(LibrarySource source, int number, Func<LibraryEpisode, LibraryEpisode> change) {
        var season = _seasons[source.Info.SourceKey];
        int index = season.FindIndex(episode => episode.Number == number);
        season[index] = change(season[index]);
    }

    public IReadOnlyList<LibraryEpisode> Episodes(LibrarySource source, Guid userId) => _seasons.GetValueOrDefault(source.Info.SourceKey) ?? [];

    public void Mark(LibrarySource source, Guid userId, IReadOnlyList<BaseItem> items, bool marksSeason) {
        List<LibraryEpisode> season = _seasons[source.Info.SourceKey];
        var marked = season.Where(episode => items.Contains(episode.Item)).ToList();
        foreach (LibraryEpisode episode in marked)
            season[season.IndexOf(episode)] = episode with { Played = true };
        Marks.Add((source.Info.SourceKey, marked.Select(episode => episode.Number).ToArray(), marksSeason));
    }
}

public class SeriesInboundTests {
    private ProgressFixture _fixture = null!;
    private FakePlayedEpisodes _played = null!;
    private SeriesInbound _inbound = null!;
    private OperationStore _store = null!;
    private OperationRunner _runner = null!;
    private CapturedLogs _logs = null!;

    [SetUp]
    public void SetUp() {
        _logs = new CapturedLogs();
        _fixture = new ProgressFixture();
        _played = new FakePlayedEpisodes();
        _inbound = new SeriesInbound(_fixture.Reader, _played, _logs.For<SeriesInbound>(), new MemoryCache(new MemoryCacheOptions()));
        (_store, _runner) = OperationTestSupport.Create(_fixture.Match.Directory);
        _fixture.Shared(_fixture.Match.Season, Range(1, 12, A), Range(13, 24, B), Range(25, 36, C), Range(37, 48, D));
        _played.Season(_fixture.Match.Season, 48, played: [1, 2, 3]);
        _played.Season(_fixture.SeasonTwo, 12);
    }

    [TearDown]
    public void TearDown() => _fixture.Dispose();

    private async Task<IReadOnlyList<RecordedAction>> Run(SeriesItem? item = null) {
        OperationRunner.Handle handle = _runner.Enqueue(_fixture.Alice, OperationKind.SyncFromTrackers, "x",
            operation => _inbound.Run(item ?? _fixture.Series, _fixture.Alice, _fixture.Match.Catalogue, true, operation))!;
        await handle.Completion;
        return _store.ReadActions(handle.OperationId);
    }

    [Test]
    public async Task EpisodesUpToEachEntrysProgressAreMarkedThroughTheMatch() {
        _fixture.Match.Catalogue.Add(A, 12, new ListState(TrackerStatus.Completed, 12, false, 0));
        _fixture.Match.Catalogue.Add(B, 12, new ListState(TrackerStatus.Watching, 5, false, 0));

        IReadOnlyList<RecordedAction> actions = await Run();

        var mark = _played.Marks.Single();
        Assert.That(mark.SourceKey, Is.EqualTo(_fixture.Match.Key));
        Assert.That(mark.Episodes, Is.EqualTo(Enumerable.Range(4, 14).ToArray()), "4–12 for A, then 13–17 for B's first five");
        Assert.That(mark.MarksSeason, Is.False);
        Assert.That(actions[0].Outcome, Is.EqualTo(OutcomeKind.Confirmed));
    }

    [Test]
    public async Task AnIgnoredEpisodeIsNeverMarkedAndKeepsTheSeasonUnmarked() {
        _fixture.Personal(_fixture.Match.Season, [Range(1, 48, A)], [Skip(5)]);
        _fixture.Match.Catalogue.Add(A, 48, new ListState(TrackerStatus.Completed, 48, false, 0));
        _played.Season(_fixture.Match.Season, 48, ignored: [7]);

        await Run();

        var mark = _played.Marks.Single();
        Assert.That(mark.Episodes, Does.Not.Contain(5), "ignored by the match");
        Assert.That(mark.Episodes, Does.Not.Contain(7), "ignored in Jellyfin");
        Assert.That(mark.Episodes, Has.Length.EqualTo(46));
        Assert.That(mark.MarksSeason, Is.False);
    }

    [Test]
    public async Task ASeasonTheTrackerCompletesIsMarkedWhole() {
        _fixture.Shared(_fixture.SeasonTwo, Range(1, null, C));
        _fixture.Match.Catalogue.Add(C, 0, new ListState(TrackerStatus.Completed, 0, false, 0));

        await Run();

        var mark = _played.Marks.Single(entry => entry.SourceKey == _fixture.SeasonTwo.Info.SourceKey);
        Assert.That(mark.Episodes, Is.EqualTo(Enumerable.Range(1, 12).ToArray()), "Completed with an unknown total marks every mapped episode");
        Assert.That(mark.MarksSeason, Is.True);
    }

    [Test]
    public async Task NothingIsMarkedWhenJellyfinIsAlreadyAsFarAsTheTracker() {
        _fixture.Match.Catalogue.Add(A, 12, new ListState(TrackerStatus.Watching, 3, false, 0));

        IReadOnlyList<RecordedAction> actions = await Run();

        Assert.That(_played.Marks.Where(mark => mark.SourceKey == _fixture.Match.Key), Is.Empty);
        Assert.That(actions[0].Outcome, Is.EqualTo(OutcomeKind.NoChange));
        Assert.That(_logs.At(LogLevel.Information)[0], Does.EndWith("\" is already played as far as AniList says"), "the season spans four entries");
    }

    [Test]
    public async Task ASeasonWithOneEntrySaysHowFarTheTrackerIs() {
        _fixture.Personal(_fixture.Match.Season, [Range(1, 48, A)], []);
        _fixture.Match.Catalogue.Add(A, 48, new ListState(TrackerStatus.Watching, 3, false, 0));

        await Run();

        Assert.That(_logs.At(LogLevel.Information)[0], Does.EndWith("\" is already played up to AniList's episode 3"));
    }

    [Test]
    public async Task PlayedEpisodesAheadOfTheTrackerAreNeverUnplayedOrTouched() {
        _played.Season(_fixture.Match.Season, 48, played: Enumerable.Range(1, 20).ToArray());
        _fixture.Match.Catalogue.Add(A, 12, new ListState(TrackerStatus.Watching, 2, false, 0));

        await Run();

        Assert.That(_played.Marks, Is.Empty);
        Assert.That(_played.Episodes(_fixture.Match.Season, _fixture.Alice).Count(episode => episode.Played), Is.EqualTo(20));
    }

    private Task<InboundSyncPreview> Preview() =>
        _inbound.Preview(_fixture.Series, _fixture.Alice, _fixture.Match.Catalogue, true, default);

    private async Task<OperationView> Apply(InboundConfirmation confirmation) {
        OperationRunner.Handle handle = _runner.Enqueue(_fixture.Alice, OperationKind.SyncFromTrackers, "preview",
            operation => _inbound.ApplyPreview(_fixture.Series, _fixture.Alice, _fixture.Match.Catalogue, true, confirmation, operation))!;
        await handle.Completion;
        return _store.Read(handle.OperationId)!;
    }

    private InboundConfirmation? Take(Guid id, Guid? user = null, Guid? item = null, ApiName? provider = null) =>
        _inbound.TakePreview(id, user ?? _fixture.Alice, item ?? _fixture.Series.Id, provider ?? _fixture.Match.Catalogue.Name);

    [Test]
    public async Task PreviewListsExactMappedEpisodesAndAppliesOnlyThoseConfirmed() {
        _played.Season(_fixture.Match.Season, 48, played: Enumerable.Range(1, 25).Where(number => number != 4).ToArray(), ignored: [11]);
        _fixture.Match.Catalogue.Add(A, 12, new ListState(TrackerStatus.Watching, 8, false, 0));
        _fixture.Match.Catalogue.Add(B, 12, new ListState(TrackerStatus.Watching, 11, false, 0));
        _fixture.Match.Catalogue.Add(C, 12);
        var preview = await Preview();
        var season = preview.Seasons.First();
        var actual = _played.Episodes(_fixture.Match.Season, _fixture.Alice);
        Assert.That(season.MarkUnplayed.Select(episode => episode.Number), Is.EqualTo(new[] { 9, 10, 12, 24 }));
        Assert.That(season.MarkUnplayed.Select(episode => episode.ItemId),
            Is.EqualTo(actual.Where(episode => episode.Number is 9 or 10 or 12 or 24).Select(episode => episode.Item.Id)));
        Assert.That(season.MarkPlayed.Select(episode => episode.Number), Is.EqualTo(new[] { 4 }));

        var result = await Apply(Take(preview.PreviewId)!);

        Assert.That(result.Message, Is.EqualTo("Marked 1 episode played and 4 episodes unplayed"));
        Assert.That(_logs.At(LogLevel.Information).Single(), Does.Match("^\\(AniList\\) Marked 1 episode of \".+\" as played and 4 as unplayed$"));
        Assert.That(_played.Saves.Where(save => !save.Played).Select(save => save.Item),
            Is.EqualTo(season.MarkUnplayed.Select(episode => episode.ItemId)));
        Assert.That(_played.Episodes(_fixture.Match.Season, _fixture.Alice).Single(episode => episode.Number == 11).Played, Is.True);
        Assert.That(Take(preview.PreviewId), Is.Null);
    }

    [TestCase("tracker")]
    [TestCase("date")]
    [TestCase("identity")]
    [TestCase("mapping")]
    [TestCase("later-season")]
    public async Task ChangesAfterPreviewRejectTheWholeOperation(string cause) {
        _played.Season(_fixture.Match.Season, 48, played: Enumerable.Range(1, 12).ToArray());
        _fixture.Match.Catalogue.Add(A, 12, new ListState(TrackerStatus.Watching, 8, false, 0));
        var preview = await Preview();

        switch (cause) {
            case "tracker":
                _fixture.Match.Catalogue.Add(A, 12, new ListState(TrackerStatus.Watching, 9, false, 0));
                break;
            case "date":
                _played.Change(_fixture.Match.Season, 9, episode => episode with { LastPlayedDate = DateTime.UnixEpoch });
                break;
            case "identity":
                _played.Change(_fixture.Match.Season, 9, episode => episode with { Item = new Episode { Id = Guid.NewGuid(), IndexNumber = 9 } });
                break;
            case "mapping":
                _fixture.Personal(_fixture.Match.Season, [Range(1, 12, A)], [Skip(9)]);
                break;
            default:
                _fixture.Shared(_fixture.SeasonTwo, Range(1, 12, A));
                break;
        }

        var operation = await Apply(Take(preview.PreviewId)!);
        Assert.That(operation.State, Is.EqualTo(OperationState.Skipped));
        Assert.That(operation.Message, Is.EqualTo(SeriesInbound.StaleMessage));
        Assert.That(_store.ReadActions(operation.OperationId).Select(action => action.Step),
            Is.EqualTo(new[] { SeriesInbound.StaleStep, SeriesInbound.StaleStep }));
        Assert.That(_played.Saves, Is.Empty);
        Assert.That(_played.Marks, Is.Empty);
    }

    [Test]
    public async Task ConfirmationIsScopedAndCanBeTakenOnce() {
        _fixture.Match.Catalogue.Add(A, 12, new ListState(TrackerStatus.Watching, 2, false, 0));
        var preview = await Preview();
        Assert.That(Take(preview.PreviewId, user: Guid.NewGuid()), Is.Null);
        Assert.That(Take(preview.PreviewId, item: Guid.NewGuid()), Is.Null);
        Assert.That(Take(preview.PreviewId, provider: ApiName.Kitsu), Is.Null);
        Assert.That(Take(preview.PreviewId), Is.Not.Null);
        Assert.That(Take(preview.PreviewId), Is.Null);
    }

    [Test]
    public async Task ARewatchUsesCompletedProgressWhenPreviewing() {
        _fixture.Match.Catalogue.Add(A, 12, new ListState(TrackerStatus.Completed, 1, true, 0));
        var preview = await Preview();
        Assert.That(preview.Seasons.First().MarkUnplayed, Is.Empty);
        Assert.That(Take(preview.PreviewId), Is.Null);
    }

    [Test]
    public async Task OnlyTheChosenSeriesIsTouched() {
        _fixture.Shared(_fixture.SeasonTwo, Range(1, 12, D));
        _fixture.Match.Catalogue.Add(D, 12, new ListState(TrackerStatus.Completed, 12, false, 0));
        var onlySeasonTwo = _fixture.Items.Add(_fixture.Series with { Id = Guid.NewGuid(), SourceKeys = [_fixture.SeasonTwo.Info.SourceKey] });

        await Run(onlySeasonTwo);

        Assert.That(_played.Marks.Select(mark => mark.SourceKey), Is.EqualTo(new[] { _fixture.SeasonTwo.Info.SourceKey }));
    }

    [Test]
    public async Task ASeasonWithNoEntryIsReportedUnresolved() {
        IReadOnlyList<RecordedAction> actions = await Run();

        Assert.That(actions.Single(action => action.TargetId == _fixture.SeasonTwo.Info.SourceKey).Outcome, Is.EqualTo(OutcomeKind.Unresolved));
    }
}
