using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Trackers;
using Moq;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Trackers;

[TestFixture]
public class RememberedReadsTests {
    private static readonly EntryRef Entry = new(ApiName.Mal, 48549, null);
    private readonly Mock<ITrackerProvider> _tracker = new();

    [SetUp]
    public void SetUp() => _tracker.Reset();

    [Test]
    public async Task AnEntryAndItsRelationsAreAskedForOnce() {
        _tracker.Setup(tracker => tracker.ReadEntry(Entry, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntryState(Entry, 12, null, default, null));
        _tracker.Setup(tracker => tracker.GetRelations(Entry, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var remembered = RememberedReads.Of(_tracker.Object);

        for (int time = 0; time < 3; time++) {
            Assert.That((await remembered.ReadEntry(Entry, CancellationToken.None))?.TotalEpisodes, Is.EqualTo(12));
            Assert.That(await remembered.GetRelations(Entry, CancellationToken.None), Is.Empty);
        }

        _tracker.Verify(tracker => tracker.ReadEntry(Entry, It.IsAny<CancellationToken>()), Times.Once);
        _tracker.Verify(tracker => tracker.GetRelations(Entry, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task AnAnswerThatCouldNotBeReadIsAskedForAgain() {
        _tracker.SetupSequence(tracker => tracker.ReadEntry(Entry, It.IsAny<CancellationToken>()))
            .ReturnsAsync((EntryState?)null).ReturnsAsync(new EntryState(Entry, 12, null, default, null));
        var remembered = RememberedReads.Of(_tracker.Object);

        Assert.That(await remembered.ReadEntry(Entry, CancellationToken.None), Is.Null);
        Assert.That(await remembered.ReadEntry(Entry, CancellationToken.None), Is.Not.Null);
    }

    [Test]
    public void WrappingTwiceKeepsWhatIsAlreadyRemembered() {
        var remembered = RememberedReads.Of(_tracker.Object);

        Assert.That(RememberedReads.Of(remembered), Is.SameAs(remembered));
    }
}
