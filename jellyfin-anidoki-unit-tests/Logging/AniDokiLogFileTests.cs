using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using jellyfin_anidoki;
using jellyfin_anidoki.Logging;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace jellyfin_anidoki_unit_tests.Logging;

public class AniDokiLogFileTests {
    private sealed class Collected : ILogEventSink, IDisposable {
        public List<LogEvent> Events { get; } = new();
        public bool Disposed { get; private set; }
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
        public void Dispose() => Disposed = true;
    }

    private string _folder = null!;
    private Collected _jellyfin = null!;
    private string? _header;

    [SetUp]
    public void SetUp() {
        _folder = Path.Combine(Path.GetTempPath(), "anidoki-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _jellyfin = new Collected();
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    /// <summary>Jellyfin's default logging.json: Information, with Microsoft and System at Warning.</summary>
    private Logger Jellyfin() => new LoggerConfiguration()
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
        .WriteTo.Sink(_jellyfin)
        .CreateLogger();

    private string[] Written(Logger wrapper, Action<Microsoft.Extensions.Logging.ILoggerFactory> log) {
        using (var factory = new SerilogLoggerFactory(wrapper, dispose: true))
            log(factory);
        // The file sink creates the file on its first line, so no file means nothing was written.
        string[] lines = Directory.GetFiles(_folder, AniDokiLogFile.FilePrefix + "*.log").SelectMany(File.ReadAllLines).ToArray();
        _header = lines.FirstOrDefault();
        return lines.Skip(1).ToArray();
    }

    private string[] Written(Action<Microsoft.Extensions.Logging.ILoggerFactory> log, LogEventLevel fileLevel = LogEventLevel.Debug) =>
        Written(AniDokiLogFile.Wrap(Jellyfin(), _folder, new LoggingLevelSwitch(fileLevel)), log);

    private IEnumerable<string> JellyfinLines() => _jellyfin.Events.Select(e => $"{e.Level} {e.RenderMessage()}");

    [Test]
    public void AniDokiDebugLinesGoToTheFileOnlyAndInformationToBoth() {
        var lines = Written(factory => {
            var logger = factory.CreateLogger("jellyfin_anidoki.SyncPipeline");
            logger.LogDebug("Resolved \"{Title}\"", "Trigun");
            logger.LogInformation("Synced \"{Title}\"", "Trigun");
        });

        Assert.That(lines, Has.Length.EqualTo(2));
        Assert.That(lines[0], Does.EndWith("] [DBG] Resolved \"Trigun\""));
        Assert.That(lines[1], Does.EndWith("] [INF] Synced \"Trigun\""));
        Assert.That(JellyfinLines(), Has.Exactly(1).StartsWith("Information Synced"));
    }

    [Test]
    public void AnAniDokiLineHasNoAddedQuotesInJellyfinsLogEither() {
        Written(factory => {
            factory.CreateLogger("jellyfin_anidoki.Sync").LogInformation("({Provider}) Updated \"{Title}\" to {Change}, {Count} left", "Kitsu", "FLCL", "episode 4", 2);
            factory.CreateLogger("Jellyfin.Server").LogInformation("Scanned {Name}", "Shows");
        });

        Assert.That(JellyfinLines(), Is.EqualTo(new[] { "Information (Kitsu) Updated \"FLCL\" to episode 4, 2 left", "Information Scanned \"Shows\"" }));
        Assert.That(_jellyfin.Events[0].Properties["Title"].ToString(), Is.EqualTo("\"FLCL\""), "the values stay with the line");
    }

    [Test]
    public void OtherSourcesReachJellyfinUnderItsOwnLevelsAndNeverTheFile() {
        var lines = Written(factory => {
            factory.CreateLogger("Emby.Server.Implementations.Library").LogInformation("Scanned");
            factory.CreateLogger("Emby.Server.Implementations.Library").LogDebug("Hidden");
            factory.CreateLogger("Microsoft.AspNetCore.Hosting").LogInformation("Request");
            factory.CreateLogger("Microsoft.AspNetCore.Hosting").LogWarning("Slow");
            factory.CreateLogger("jellyfin_anidoki_other").LogInformation("Not ours");
        });

        Assert.That(lines, Is.Empty);
        Assert.That(JellyfinLines(), Is.EqualTo(new[] { "Information Scanned", "Warning Slow", "Information Not ours" }));
    }

    [Test]
    public void WithDebugSwitchedOffTheFileStartsAtInformation() {
        var lines = Written(factory => {
            var logger = factory.CreateLogger("jellyfin_anidoki.Sync");
            logger.LogDebug("Step");
            logger.LogInformation("Done");
        }, LogEventLevel.Information);

        Assert.That(lines, Has.Length.EqualTo(1));
        Assert.That(lines[0], Does.EndWith("] [INF] Done"));
    }

    [Test]
    public void TheSwitchAppliesToTheNextLine() {
        var level = new LoggingLevelSwitch(LogEventLevel.Debug);
        var lines = Written(AniDokiLogFile.Wrap(Jellyfin(), _folder, level), factory => {
            var logger = factory.CreateLogger("jellyfin_anidoki.Sync");
            logger.LogDebug("Before");
            level.MinimumLevel = LogEventLevel.Information;
            logger.LogDebug("After");
        });

        Assert.That(lines.Single(), Does.Contain("Before"));
    }

    [Test]
    public void EachLineHasItsDateWithoutATimeZone() {
        var lines = Written(factory => factory.CreateLogger("jellyfin_anidoki.Sync").LogInformation("Done"));

        Assert.That(lines.Single(), Does.Match(@"^\[\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}\] \[INF\] Done$"));
    }

    [Test]
    public void TheFileStartsWithTheVersionsAndTheTimeZone() {
        Written(factory => factory.CreateLogger("jellyfin_anidoki.Sync").LogInformation("Done"));

        Assert.That(_header, Does.Match(@"\] \[INF\] AniDoki \d+\.\d+\.\d+(\.\d+)? on Jellyfin \d+\.\d+\.\d+, times are UTC[+-]\d\d:\d\d$"));
    }

    [Test]
    public void TheHeaderIsWrittenAgainOnlyWhenTheDayOrTimeZoneChanges() {
        var noon = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.FromHours(1));

        Assert.That(new[] { noon, noon.AddHours(3), noon.AddDays(1), noon.AddDays(1).ToOffset(TimeSpan.FromHours(2)) }
            .Select(new AniDokiLogFile.HeaderMoments().IsDue), Is.EqualTo(new[] { true, false, true, true }));
    }

    [Test]
    public void ALineCarriesTheInnermostLabel() {
        var playback = Guid.Parse("2cf8caf9-4042-49c0-a8bd-53333eef42da");
        var sync = Guid.Parse("14d15dc7-9e1b-4c55-8d0e-2b7f0c1a9d34");
        var lines = Written(factory => {
            var logger = factory.CreateLogger("jellyfin_anidoki.SyncPipeline");
            using (logger.Label("Playback", playback)) {
                logger.LogInformation("Counted");
                using (logger.Label("Sync", sync)) {
                    logger.LogInformation("Updated");
                    using (logger.Label("Discord"))
                        logger.LogInformation("Sent");
                }
            }
            logger.LogInformation("Outside");
        });

        Assert.That(lines.Select(line => line[(line.IndexOf("[INF] ", StringComparison.Ordinal) + 6)..]),
            Is.EqualTo(new[] { "[Playback 2cf8caf9] Counted", "[Sync 14d15dc7] Updated", "[Discord] Sent", "Outside" }));
    }

    [Test]
    public void WithoutALabelTheClassGivesOne() {
        var lines = Written(factory => {
            factory.CreateLogger("jellyfin_anidoki.Notifications.Discord.DiscordNotificationDispatcher").LogInformation("Sent a test message");
            factory.CreateLogger("jellyfin_anidoki.Plugin").LogWarning("Could not save the settings version");
        });

        Assert.That(lines[0], Does.EndWith("[INF] [Discord] Sent a test message"));
        Assert.That(lines[1], Does.EndWith("[WRN] [Startup] Could not save the settings version"));
    }

    [Test]
    public void ClosingTheWrapperClosesJellyfinsLogger() {
        var wrapper = AniDokiLogFile.Wrap(Jellyfin(), _folder, new LoggingLevelSwitch());

        wrapper.Dispose();

        Assert.That(_jellyfin.Disposed, Is.True, "Jellyfin closes only the wrapper at shutdown; its own sinks must still flush");
    }

    private const string Current = "/config/plugins/AniDoki_2.4.0.0/jellyfin-anidoki.dll";

    [TestCase(Current, true, false, TestName = "A restart reloads the same DLL, which is no second copy")]
    [TestCase("/config/plugins/AniDoki_2.3.0.0/jellyfin-anidoki.dll", false, false, TestName = "An update's old folder is gone, so it is no second copy")]
    [TestCase(null, true, false, TestName = "A load that recorded no path counts as a restart")]
    [TestCase("/config/plugins/AniDoki_2.3.0.0/jellyfin-anidoki.dll", true, true, TestName = "An old folder still installed is a second copy")]
    public void ASecondCopyIsOnlyAnotherInstalledDll(string? earlier, bool earlierExists, bool expected) =>
        Assert.That(AniDokiLogFile.IsSecondCopy(earlier, Current, _ => earlierExists), Is.EqualTo(expected));
}
