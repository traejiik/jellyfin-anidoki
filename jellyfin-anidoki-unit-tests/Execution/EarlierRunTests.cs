using System;
using jellyfin_anidoki.Execution;
using jellyfin_anidoki.Planning;
using jellyfin_anidoki.Trackers;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Execution;

/// <summary>When a rewatch may be counted by an update that runs again.</summary>
[TestFixture]
public class EarlierRunTests {
    private static EntryState Entry(int progress, TrackerStatus status, int? count, bool rewatching = false, int id = 500) =>
        new(new EntryRef(ApiName.AniList, id, null), 12, new ListState(status, progress, rewatching, count), DateTimeOffset.UnixEpoch);

    private static readonly EntryState Completed = Entry(12, TrackerStatus.Completed, 1);

    private static Write Finish(EntryState read) => new(new EntryChange(12, TrackerStatus.Completed, RewatchTransition.Finish), "rewatch-count", read);

    [Test]
    public void AnEntryWithNoRecordOfAWriteIsUnclearOnlyAfterACutOff() {
        Write write = Finish(Completed);

        Assert.That(new EarlierRun([], true).Guard(write, Completed, true), Is.EqualTo(new Skip("rewatch-unclear")));
        Assert.That(new EarlierRun([], false).Guard(write, Completed, true), Is.SameAs(write));
        Assert.That(new EarlierRun([Entry(12, TrackerStatus.Completed, 1, id: 501)], false).Guard(write, Completed, true), Is.SameAs(write), "another entry says nothing about this one");
    }

    [Test]
    public void AnEntryThatChangedSinceAlreadyHasTheUpdate() {
        Assert.That(new EarlierRun([Entry(11, TrackerStatus.Watching, 1)], true).Guard(Finish(Completed), Completed, true), Is.EqualTo(new NoChange("already-watched")));
        Assert.That(new EarlierRun([Entry(12, TrackerStatus.Completed, 0)], true).Guard(Finish(Completed), Completed, true), Is.EqualTo(new NoChange("already-watched")));
        Assert.That(new EarlierRun([Entry(11, TrackerStatus.Watching, null)], true).Guard(Finish(Completed), Completed, false), Is.EqualTo(new NoChange("already-watched")));
    }

    [Test]
    public void AnUnchangedEntryIsWrittenOnlyWhenItsCountCanBeSeen() {
        Write write = Finish(Completed);

        Assert.That(new EarlierRun([Completed], true).Guard(write, Completed, true), Is.SameAs(write));
        Assert.That(new EarlierRun([Completed], true).Guard(write, Completed, false), Is.EqualTo(new Skip("rewatch-unclear")));
    }

    [Test]
    public void OtherChangesAreNeverHeldBack() {
        EntryState rewatching = Entry(11, TrackerStatus.Watching, 1, rewatching: true);
        var progress = new Write(new EntryChange(5, TrackerStatus.Watching), "progress", Entry(4, TrackerStatus.Watching, 0));
        var start = new Write(new EntryChange(1, TrackerStatus.Completed, RewatchTransition.Start), "progress", Completed);

        Assert.That(new EarlierRun([], true).Guard(progress, progress.PlannedAgainst, true), Is.SameAs(progress));
        Assert.That(new EarlierRun([], true).Guard(start, Completed, true), Is.SameAs(start));
        Assert.That(new EarlierRun([], true).Guard(Finish(rewatching), rewatching, true), Is.InstanceOf<Write>(), "it is still being rewatched, so the finish did not arrive");
    }
}
