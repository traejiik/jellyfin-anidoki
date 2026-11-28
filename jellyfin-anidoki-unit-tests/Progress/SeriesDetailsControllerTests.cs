using System;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using jellyfin_anidoki;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Progress;
using jellyfin_anidoki.Settings;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Progress;

public class SeriesDetailsControllerTests {
    private ProgressFixture _fixture = null!;
    private MemoryCache _memory = null!;
    private Plugin _plugin = null!;

    [SetUp]
    public void SetUp() {
        _fixture = new ProgressFixture();
        _memory = new MemoryCache(new MemoryCacheOptions());
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(item => item.PluginsPath).Returns(_fixture.Match.Directory);
        paths.SetupGet(item => item.PluginConfigurationsPath).Returns(_fixture.Match.Directory);
        paths.SetupGet(item => item.DataPath).Returns(_fixture.Match.Directory);
        var xml = new Mock<IXmlSerializer>();
        xml.Setup(serializer => serializer.DeserializeFromFile(typeof(PluginConfiguration), It.IsAny<string>())).Returns(new PluginConfiguration());
        _plugin = new Plugin(paths.Object, new Mock<IServerConfigurationManager>().Object, xml.Object, NullLogger<Plugin>.Instance);
        _plugin.Configuration.enableUserPages = true;
    }

    [TearDown]
    public void TearDown() {
        _memory.Dispose();
        _fixture.Dispose();
    }

    private SeriesDetailsController As(User user) {
        // Every collaborator that would reach the network is strict: these requests must stop before any read.
        var http = new Mock<IHttpClientFactory>(MockBehavior.Strict).Object;
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(path => path.CachePath).Returns(_fixture.Match.Directory);
        var arm = new ArmClient(http, NullLogger<ArmClient>.Instance, () => null);
        var sources = new ProgressSources(_fixture.Match.Library, _fixture.Items, _fixture.Match.WatchState, _fixture.Match.Store, arm,
            new AnimeListSource(http, paths.Object, NullLogger<AnimeListSource>.Instance, () => null), TimeProvider.System,
            NullLogger<ProgressSources>.Instance);
        var details = new SeriesDetails(_fixture.Items, sources, _fixture.Reader, _fixture.Match.Trackers,
            new AniListAiring(http, _memory, TimeProvider.System, NullLogger<AniListAiring>.Instance),
            new AniListPublicRelations(http, _memory, NullLogger<AniListPublicRelations>.Instance),
            new RelatedMerger(arm, NullLogger<RelatedMerger>.Instance), NullLogger<SeriesDetails>.Instance);
        return new SeriesDetailsController(_fixture.Match.Users.Object, details) {
            ControllerContext = new ControllerContext {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimValues.UserId, user.Id.ToString())])) }
            }
        };
    }

    [TestCase("AniList")]
    [TestCase("Nope:1")]
    [TestCase("AniList:x")]
    [TestCase("1:5")]
    [TestCase("anilist:5")]
    [TestCase("AniList:1|AniList:2")]
    public async Task RelatedRejectsAMalformedOrRepeatedEntry(string entries) {
        var result = await As(_fixture.Match.Alice).ReadRelated(_fixture.Series.Id, null, entries.Split('|'), CancellationToken.None);

        Assert.That(result.Result, Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task RelatedRejectsAnUnlinkedEntry() {
        var result = await As(_fixture.Match.Alice).ReadRelated(_fixture.Series.Id, null, ["Kitsu:7"], CancellationToken.None);

        Assert.That(result.Result, Is.InstanceOf<UnprocessableEntityObjectResult>());
        Assert.That(((UnprocessableEntityObjectResult)result.Result!).Value, Is.EqualTo("The tracker is not linked."));
    }
}
