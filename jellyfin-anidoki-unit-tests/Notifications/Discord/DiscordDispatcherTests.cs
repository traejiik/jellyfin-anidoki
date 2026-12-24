using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Notifications.Discord;
using Jellyfin.Database.Implementations.Entities;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki.Trackers.Simkl;
using jellyfin_anidoki_unit_tests.Logging;
using jellyfin_anidoki_unit_tests.Operations;
using jellyfin_anidoki_unit_tests.Trackers.AniList;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Notifications.Discord;

[TestFixture, NonParallelizable]
public class DiscordDispatcherTests {
    private string _directory = null!;
    private Guid _user;
    private DiscordSettingsService _settings = null!;
    private DiscordNotificationDispatcher _dispatcher = null!;
    private Handler _handler = null!;
    private long _revision;
    private MutableTime _clock = null!;
    private NotificationEventStore _notifications = null!;
    private Mock<ILibraryManager> _library = null!;
    private Mock<ISessionManager> _sessions = null!;
    private CapturedLogs _logs = null!;
    private sealed class Handler : HttpMessageHandler {
        public int Calls;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Body = "{\"id\":\"123456789012345678\"}";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
        }
    }
    [SetUp]
    public void Setup() {
        _directory = Path.Combine(Path.GetTempPath(), "discord-dispatcher-" + Guid.NewGuid());
        Directory.CreateDirectory(_directory);
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.PluginsPath).Returns(_directory);
        paths.SetupGet(p => p.PluginConfigurationsPath).Returns(_directory);
        paths.SetupGet(p => p.DataPath).Returns(_directory);
        var xml = new Mock<IXmlSerializer>();
        xml.Setup(x => x.DeserializeFromFile(typeof(PluginConfiguration), It.IsAny<string>()))
            .Returns(new PluginConfiguration { callbackUrl = "https://jf.example" });
        _ = new Plugin(paths.Object, new Mock<IServerConfigurationManager>().Object, xml.Object, NullLogger<Plugin>.Instance);
        _user = Guid.NewGuid();
        _settings = new();
        _revision = _settings.Save(_user, new(true, DiscordWebhookAction.Replace,
            "https://discord.com/api/webhooks/123456789012345678/fixture", 0)).Settings!.Revision;
        _handler = new();
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(c => c.CreateClient("AniDokiDiscord")).Returns(() => new HttpClient(_handler, false));
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUserById(_user)).Returns(new User("test", "auth", "reset") { Id = _user });
        _clock = new MutableTime(DateTimeOffset.UtcNow);
        _notifications = new NotificationEventStore(() => _clock.Now);
        _library = new Mock<ILibraryManager>();
        _sessions = new Mock<ISessionManager>();
        _sessions.SetupGet(s => s.Sessions).Returns([]);
        _dispatcher = new(_settings, new(clients.Object), new(new Mock<IImageProcessor>().Object),
            users.Object, _library.Object, Mock.Of<IServerApplicationHost>(host => host.SystemId == "server"), _clock, _notifications, _sessions.Object,
            (_logs = new CapturedLogs()).For<DiscordNotificationDispatcher>());
    }
    [TearDown]
    public async Task Cleanup() {
        await _dispatcher.StopAsync(CancellationToken.None);
        _dispatcher.Dispose();
        Directory.Delete(_directory, true);
    }
    [TestCase(HttpStatusCode.OK, DiscordDeliveryKind.Delivered)]
    [TestCase(HttpStatusCode.InternalServerError, DiscordDeliveryKind.Unconfirmed)]
    [TestCase(HttpStatusCode.Forbidden, DiscordDeliveryKind.Rejected)]
    public async Task TerminalReceiptSendsOnceAndNeverRetriesAmbiguousFailure(HttpStatusCode status, DiscordDeliveryKind expected) {
        _handler.Status = status;
        var completion = _dispatcher.Test(_user, _revision, null)!;
        await _dispatcher.StartAsync(CancellationToken.None);
        Assert.That((await completion.WaitAsync(TimeSpan.FromSeconds(5))).Kind, Is.EqualTo(expected));
        Assert.That(_handler.Calls, Is.EqualTo(1));
        if (expected == DiscordDeliveryKind.Rejected)
            Assert.That(_settings.Destination(_user, _revision), Is.Null);
    }
    [Test]
    public async Task OnlyExplicitRateLimitIsRetriedAndStopsAfterTwoRetries() {
        _handler.Status = HttpStatusCode.TooManyRequests;
        _handler.Body = "{\"retry_after\":0,\"global\":true}";
        var completion = _dispatcher.Test(_user, _revision, null)!;
        await _dispatcher.StartAsync(CancellationToken.None);
        Assert.That((await completion.WaitAsync(TimeSpan.FromSeconds(5))).Kind, Is.EqualTo(DiscordDeliveryKind.RateLimited));
        Assert.That(_handler.Calls, Is.EqualTo(3));
    }
    [Test]
    public async Task ReplacedWebhookCancelsAlreadyQueuedJobWithoutAnHttpRequest() {
        var completion = _dispatcher.Test(_user, _revision, null)!;
        _settings.Save(_user, new(false, DiscordWebhookAction.Clear, null, _revision));
        await _dispatcher.StartAsync(CancellationToken.None);
        Assert.That((await completion.WaitAsync(TimeSpan.FromSeconds(5))).Kind, Is.EqualTo(DiscordDeliveryKind.Cancelled));
        Assert.That(_handler.Calls, Is.Zero);
    }
    [Test]
    public void OnlyMeaningfulConfirmedResultsEnterQueueAndOperationIsDeduplicated() {
        var summary = new SyncOperationSummary(Guid.NewGuid(), _user, Guid.NewGuid(), Guid.NewGuid(), "Show", 1, null,
            "Episode", false, DateTimeOffset.UtcNow, SyncNotificationTrigger.Playback, []);
        Assert.That(_dispatcher.Enqueue(summary), Is.False);
        summary = summary with { Outcomes = [new(ApiName.AniList, "1", "Show", OutcomeKind.Confirmed, 1, null, false, "progress", true)] };
        Assert.That(_dispatcher.Enqueue(summary), Is.True);
        Assert.That(_dispatcher.Enqueue(summary), Is.False);
        for (int i = 1; i < 10; i++)
            Assert.That(_dispatcher.Enqueue(summary with { OperationId = Guid.NewGuid() }), Is.True);
        Assert.That(_dispatcher.Enqueue(summary with { OperationId = Guid.NewGuid() }), Is.False);
    }

    // ---- What the log says about a delivery ----

    [TestCase(HttpStatusCode.OK, LogLevel.Information, "Sent the result for TRIGUN to Discord")]
    [TestCase(HttpStatusCode.InternalServerError, LogLevel.Warning, "Could not send the result for TRIGUN to Discord: Discord delivery could not be confirmed. It will not be resent automatically.")]
    [TestCase(HttpStatusCode.Forbidden, LogLevel.Warning, "Could not send the result for TRIGUN to Discord: Discord rejected this webhook. Replace it or send a test before resuming.")]
    public async Task EveryDeliveryLeavesOneLine(HttpStatusCode status, LogLevel level, string line) {
        _handler.Status = status;
        ShowIsVisible();
        _dispatcher.Enqueue(Played());
        await _dispatcher.StartAsync(CancellationToken.None);
        await OperationTestSupport.WaitUntil(() => _logs.Entries.Count > 0);
        await Settle();

        var entry = _logs.Entries.Single();
        Assert.That((entry.Level, entry.Message), Is.EqualTo((level, line)));
        Assert.That(_handler.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task ARateLimitedDeliveryIsLoggedOnceItIsGivenUp() {
        _handler.Status = HttpStatusCode.TooManyRequests;
        _handler.Body = "{\"retry_after\":0,\"global\":true}";
        ShowIsVisible();
        _dispatcher.Enqueue(Played());
        await _dispatcher.StartAsync(CancellationToken.None);
        await OperationTestSupport.WaitUntil(() => _logs.At(LogLevel.Warning).Length > 0);

        Assert.That(_logs.At(LogLevel.Debug), Has.Length.EqualTo(2), "two waits before two retries");
        Assert.That(_logs.At(LogLevel.Warning), Is.EqualTo(new[] { "Could not send the result for TRIGUN to Discord: Discord rate limited delivery." }));
    }

    [Test]
    public async Task ADeliveryThatWaitedTooLongIsLogged() {
        _dispatcher.Enqueue(Played());
        _clock.Now += TimeSpan.FromMinutes(3);
        await _dispatcher.StartAsync(CancellationToken.None);
        await OperationTestSupport.WaitUntil(() => _logs.Entries.Count > 0);

        Assert.That(_logs.At(LogLevel.Warning), Is.EqualTo(new[] { "Could not send the result for TRIGUN to Discord: It waited too long." }));
    }

    [Test]
    public async Task ATestMessageIsLoggedAsOneAndTheWebhookNeverIs() {
        var completion = _dispatcher.Test(_user, _revision, null)!;
        await _dispatcher.StartAsync(CancellationToken.None);
        await completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(_logs.At(LogLevel.Information), Is.EqualTo(new[] { "Sent a test message to Discord" }));
        Assert.That(_logs.Entries.Any(entry => entry.Message.Contains("webhooks", StringComparison.Ordinal)), Is.False);
    }

    private void ShowIsVisible() {
        var item = new Mock<BaseItem>();
        item.Setup(i => i.IsVisible(It.IsAny<User>(), It.IsAny<bool>())).Returns(true);
        _library.Setup(library => library.GetItemById(It.IsAny<Guid>())).Returns(item.Object);
    }

    // ---- Phase 7 D10: Discord only when Jellyfin could not show the result ----
    private UserConfig Own => (Plugin.Instance?.PluginConfiguration.UserConfig ?? []).Single(u => u.UserId == _user);

    private void OnlyWhenUnseen() => Own.DiscordOnlyWhenUnseen = true;

    private SyncOperationSummary Played(string? session = "session", SyncNotificationTrigger trigger = SyncNotificationTrigger.Playback) =>
        new(Guid.NewGuid(), _user, Guid.NewGuid(), Guid.NewGuid(), "TRIGUN", 4, null, "Love & Peace", false, _clock.Now, trigger,
            [new(ApiName.AniList, "6", "Trigun", OutcomeKind.Confirmed, 4, Status.Watching, false, "progress", true)], session);

    private void PlayingSession(bool showsMessages) {
        var session = new SessionInfo(_sessions.Object, NullLogger.Instance) { Id = "session", UserId = _user, DeviceId = "device" };
        session.Capabilities = new ClientCapabilities { SupportedCommands = showsMessages ? [GeneralCommandType.DisplayMessage] : [] };
        _sessions.SetupGet(s => s.Sessions).Returns([session]);
    }

    // The library knows no items, so a job that reached the Discord path stops there; the lookup shows that it did.
    private bool WentToDiscord(SyncOperationSummary summary) =>
        _library.Invocations.Any(call => call.Method.Name == nameof(ILibraryManager.GetItemById) && call.Arguments.Contains(summary.SourceItemId));

    private int NativeMessages => _sessions.Invocations.Count(call => call.Method.Name == nameof(ISessionManager.SendMessageCommand));

    // Long enough for the dispatcher's 100 ms loop to have picked up anything that was due.
    private static Task Settle() => Task.Delay(400);

    [Test]
    public void NothingIsQueuedForDiscordWhileUsersCannotSetUpNotifications() {
        Plugin.Instance!.PluginConfiguration.AllowUserNotifications = false;

        Assert.That(_dispatcher.Enqueue(Played()), Is.False);
        Assert.That(_settings.Read(_user).HasWebhook, Is.True, "the user's webhook is kept");

        Plugin.Instance.PluginConfiguration.AllowUserNotifications = true;
        Assert.That(_dispatcher.Enqueue(Played()), Is.True);
    }

    [Test]
    public async Task TheUsersDiscordSaveAndTestAreRefusedWhileTheAdminManagesNotifications() {
        Plugin.Instance!.PluginConfiguration.AllowUserNotifications = false;
        var controller = new DiscordNotificationController(
            new AuthenticatedSessionResolver(new Mock<IAuthorizationContext>().Object, _sessions.Object, new Mock<IUserManager>().Object),
            _settings, _dispatcher, new(new Mock<IImageProcessor>().Object), new Mock<IUserManager>().Object, _library.Object,
            new Mock<IServerApplicationHost>().Object) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };

        foreach (var result in new[] { await controller.Save(new(false, DiscordWebhookAction.Keep, null, _revision)), await controller.Test(new(_revision)) }) {
            var refused = (ObjectResult)result;
            Assert.That(refused.StatusCode, Is.EqualTo(403));
            Assert.That(JsonSerializer.SerializeToElement(refused.Value).GetProperty("message").GetString(), Is.EqualTo(NotificationPermission.ManagedMessage));
        }
        Assert.That(_settings.Read(_user).Enabled, Is.True, "nothing was saved");
    }

    [Test]
    public async Task AlwaysPostsAPlaybackResultAtOnceAsBefore() {
        PlayingSession(showsMessages: true);
        var summary = Played();
        Assert.That(_dispatcher.Enqueue(summary), Is.True);
        await _dispatcher.StartAsync(CancellationToken.None);

        await OperationTestSupport.WaitUntil(() => WentToDiscord(summary));
        Assert.That(NativeMessages, Is.Zero);
    }

    [Test]
    public async Task AToastItsSessionFetchedSendsNothing() {
        OnlyWhenUnseen();
        PlayingSession(showsMessages: true);
        var summary = Played();
        var cursor = _notifications.Read(_user, "session", null).Cursor;
        _notifications.Publish(new NotificationEvent(Guid.NewGuid(), summary.OperationId, 0, _clock.Now, _user, "session", summary.SourceItemId,
            "TRIGUN", 4, false, summary.Outcomes));
        _notifications.Read(_user, "session", cursor);
        _dispatcher.Enqueue(summary);
        await _dispatcher.StartAsync(CancellationToken.None);

        _clock.Now += DeliveryGate.Wait;
        await Settle();

        Assert.That((WentToDiscord(summary), NativeMessages), Is.EqualTo((false, 0)));
    }

    [Test]
    public async Task AnUnseenResultIsShownByJellyfinInsteadOfDiscord() {
        OnlyWhenUnseen();
        PlayingSession(showsMessages: true);
        var summary = Played();
        _dispatcher.Enqueue(summary);
        await _dispatcher.StartAsync(CancellationToken.None);

        _clock.Now += DeliveryGate.Wait;
        await OperationTestSupport.WaitUntil(() => NativeMessages == 1);

        var message = (MessageCommand)_sessions.Invocations.Single(call => call.Method.Name == nameof(ISessionManager.SendMessageCommand)).Arguments[2];
        Assert.That((message.Header, message.Text, message.TimeoutMs), Is.EqualTo(("AniDōki", "Logged to AniList: TRIGUN, episode 4", (long?)10_000)));
        await Settle();
        Assert.That(WentToDiscord(summary), Is.False);
    }

    [Test]
    public async Task AnUnseenResultInAnAppWithoutMessagesWaitsThenGoesToDiscord() {
        OnlyWhenUnseen();
        PlayingSession(showsMessages: false);
        var summary = Played();
        _dispatcher.Enqueue(summary);
        await _dispatcher.StartAsync(CancellationToken.None);

        await Settle();
        Assert.That(WentToDiscord(summary), Is.False, "not before the wait");
        _clock.Now += DeliveryGate.Wait;

        await OperationTestSupport.WaitUntil(() => WentToDiscord(summary));
        Assert.That(NativeMessages, Is.Zero);
    }

    [Test]
    public async Task AMessageJellyfinCouldNotSendGoesToDiscord() {
        OnlyWhenUnseen();
        PlayingSession(showsMessages: true);
        _sessions.Setup(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("fixture"));
        var summary = Played();
        _dispatcher.Enqueue(summary);
        await _dispatcher.StartAsync(CancellationToken.None);

        _clock.Now += DeliveryGate.Wait;

        await OperationTestSupport.WaitUntil(() => WentToDiscord(summary));
    }

    [Test]
    public async Task AResultWithoutASessionSendsAtOnce() {
        OnlyWhenUnseen();
        var summary = Played(session: null, trigger: SyncNotificationTrigger.LegacyManual);
        _dispatcher.Enqueue(summary);
        await _dispatcher.StartAsync(CancellationToken.None);

        await OperationTestSupport.WaitUntil(() => WentToDiscord(summary));
    }

    [Test]
    public void AManualCardNeverGoesToDiscordUnderTheSetting() {
        OnlyWhenUnseen();
        Assert.That(_dispatcher.Enqueue(Played(session: null, trigger: SyncNotificationTrigger.ConfirmedManual)), Is.False);
    }

    [Test]
    public async Task SwitchingBackToAlwaysWhileWaitingPostsIt() {
        OnlyWhenUnseen();
        PlayingSession(showsMessages: true);
        var summary = Played();
        _dispatcher.Enqueue(summary);
        await _dispatcher.StartAsync(CancellationToken.None);
        Own.DiscordOnlyWhenUnseen = false;

        _clock.Now += DeliveryGate.Wait;

        await OperationTestSupport.WaitUntil(() => WentToDiscord(summary));
        Assert.That(NativeMessages, Is.Zero);
    }
}
