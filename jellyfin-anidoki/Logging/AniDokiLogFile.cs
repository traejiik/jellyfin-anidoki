using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using MediaBrowser.Controller;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace jellyfin_anidoki.Logging;

/// <summary>
/// Copies AniDōki's log lines to their own daily file in Jellyfin's log folder (anidoki_YYYYMMDD.log), so an admin can
/// download them from Dashboard → Logs. Jellyfin logs through Serilog's static logger and ignores logging providers a
/// plugin registers, so the copy is made by wrapping that logger once at plugin start: every event still reaches
/// Jellyfin's logger, under its own levels and overrides, and AniDōki's events also reach the file.
/// </summary>
public static class AniDokiLogFile {
    public const string FilePrefix = "anidoki_";
    private const string Category = "jellyfin_anidoki";

    /// <summary>
    /// Marks the process as already writing the file. Static fields belong to one load of this assembly, and every load
    /// that attached would add a writer of its own to the same file, so the mark lives on the AppDomain, which every load
    /// shares.
    /// </summary>
    private const string AttachedKey = "jellyfin_anidoki.LogFile.Folder";

    /// <summary>The DLL of the load that last attached, so a reload of the same DLL is told from a second copy.</summary>
    private const string LocationKey = "jellyfin_anidoki.LogFile.Location";

    /// <summary>The level switch the attached wrapper reads, so a later load's admin setting still reaches the file.</summary>
    private const string LevelKey = "jellyfin_anidoki.LogFile.Level";

    private static readonly object Gate = new();

    /// <summary>The file's lowest level: Debug, or Information while the admin has debug lines switched off.</summary>
    private static LoggingLevelSwitch FileLevel = new(LogEventLevel.Debug);

    /// <summary>The folder the file is written to, or null when it could not be set up (Jellyfin's log still has every line).</summary>
    public static string? Folder { get; private set; }

    /// <summary>Applies the admin's choice; takes effect for the next line.</summary>
    public static void IncludeDebugLines(bool include) =>
        FileLevel.MinimumLevel = include ? LogEventLevel.Debug : LogEventLevel.Information;

    /// <summary>
    /// Wraps Jellyfin's logger, once. Loggers created afterwards (every AniDōki logger) write through the wrapper.
    /// Does nothing when Jellyfin's log folder is unknown.
    /// </summary>
    public static void Attach() {
        lock (Gate) {
            if (Folder != null)
                return;
            AppDomain domain = AppDomain.CurrentDomain;
            // Another load's gate is not this one; the AppDomain lock is the one both share.
            lock (domain) {
                string own = typeof(AniDokiLogFile).Assembly.Location;
                if (domain.GetData(AttachedKey) is string attached) {
                    // An earlier load already writes the file; its wrapper takes this load's lines too, and reads the
                    // level switch it was given, so this load takes that switch over.
                    Folder = attached;
                    if (domain.GetData(LevelKey) is LoggingLevelSwitch shared)
                        FileLevel = shared;
                    string? earlier = domain.GetData(LocationKey) as string;
                    domain.SetData(LocationKey, own);
                    var logger = Log.Logger.ForContext(Constants.SourceContextPropertyName, typeof(AniDokiLogFile).FullName);
                    if (IsSecondCopy(earlier, own, File.Exists))
                        logger.Warning("A second copy of AniDoki was loaded from {Path}; remove older AniDoki folders and restart Jellyfin", earlier);
                    else
                        logger.Debug("AniDoki was loaded again after a restart, the log goes on");
                    return;
                }
                string? folder = Environment.GetEnvironmentVariable("JELLYFIN_LOG_DIR");
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                    return;
                Log.Logger = Wrap(Log.Logger, folder, FileLevel);
                domain.SetData(AttachedKey, folder);
                domain.SetData(LocationKey, own);
                domain.SetData(LevelKey, FileLevel);
                Folder = folder;
            }
        }
    }

    /// <summary>
    /// True when the earlier load came from another DLL that is still installed. Jellyfin restarts without leaving its
    /// process, so it loads the same DLL again (same path), or after an update a new folder whose old one is gone; only an
    /// old folder left in place is a second copy. An earlier load that recorded no path is taken as a restart.
    /// </summary>
    internal static bool IsSecondCopy(string? earlier, string own, Func<string, bool> exists) =>
        !string.IsNullOrEmpty(earlier) && !string.Equals(earlier, own, StringComparison.Ordinal) && exists(earlier);

    /// <summary>
    /// A logger that hands every event to <paramref name="jellyfin"/> and also writes AniDōki's events at
    /// <paramref name="fileLevel"/> and above to the file.
    /// </summary>
    internal static Logger Wrap(ILogger jellyfin, string folder, LoggingLevelSwitch fileLevel) =>
        new LoggerConfiguration()
            // Never stricter than Jellyfin's default level, and never above Debug, so a Debug override in Jellyfin's
            // logging.json still works; AniDōki's Debug always passes, for the file.
            .MinimumLevel.Is(Min(LowestEnabled(jellyfin), LogEventLevel.Debug))
            .MinimumLevel.Override(Category, LogEventLevel.Debug)
            .WriteTo.Sink(new ToJellyfin(jellyfin))
            .WriteTo.Logger(file => file
                .MinimumLevel.ControlledBy(fileLevel)
                .Filter.ByIncludingOnly(IsAniDoki)
                .Enrich.With<Label>()
                .WriteTo.Sink(new WithHeader(OpenFile(folder))))
            .CreateLogger();

    private static Logger OpenFile(string folder) =>
        new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.File(Path.Combine(folder, FilePrefix + ".log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                fileSizeLimitBytes: 20_000_000,
                rollOnFileSizeLimit: true,
                // Appends each line at the end of the file under a lock, so a second writer (another process
                // sharing the log folder) interleaves whole lines instead of overwriting this one's.
                shared: true,
                // :l leaves out the quotes Serilog puts around text; a message that names a title quotes it itself.
                outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{Level:u3}] {Label}{Message:l}{NewLine}{Exception}")
            .CreateLogger();

    private static LogEventLevel Min(LogEventLevel first, LogEventLevel second) => first < second ? first : second;

    private static LogEventLevel LowestEnabled(ILogger logger) {
        foreach (LogEventLevel level in Enum.GetValues<LogEventLevel>()) {
            if (logger.IsEnabled(level))
                return level;
        }
        return LogEventLevel.Fatal;
    }

    private static string? Source(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue(Constants.SourceContextPropertyName, out var value) && value is ScalarValue { Value: string name } ? name : null;

    private static bool IsAniDoki(LogEvent logEvent) =>
        Source(logEvent) is { } name && (name == Category || name.StartsWith(Category + ".", StringComparison.Ordinal));

    /// <summary>
    /// Hands each event to Jellyfin's logger under the event's own source, so Jellyfin's per-source level overrides
    /// (Microsoft and System at Warning) still decide what reaches its log. Disposing it flushes Jellyfin's logger, as
    /// Jellyfin's shutdown now closes the wrapper.
    /// </summary>
    private sealed class ToJellyfin(ILogger jellyfin) : ILogEventSink, IDisposable {
        private readonly ConcurrentDictionary<string, ILogger> _bySource = new();

        public void Emit(LogEvent logEvent) {
            string? source = Source(logEvent);
            ILogger target = source == null ? jellyfin : _bySource.GetOrAdd(source, name => jellyfin.ForContext(Constants.SourceContextPropertyName, name));
            if (target.IsEnabled(logEvent.Level))
                target.Write(IsAniDoki(logEvent) ? WithoutAddedQuotes(logEvent) : logEvent);
        }

        /// <summary>
        /// Serilog puts quotes around every text a message takes in, which doubles those around a title. Format "l" leaves them
        /// out, as the file's own output does.
        /// </summary>
        private static LogEvent WithoutAddedQuotes(LogEvent logEvent) {
            var template = new MessageTemplate(logEvent.MessageTemplate.Tokens.Select(token => token is PropertyToken { Format: null } property
                    && logEvent.Properties.GetValueOrDefault(property.PropertyName) is ScalarValue { Value: string }
                ? new PropertyToken(property.PropertyName, property.ToString(), "l", property.Alignment, property.Destructuring) : token));
            return new LogEvent(logEvent.Timestamp, logEvent.Level, logEvent.Exception, template,
                logEvent.Properties.Select(property => new LogEventProperty(property.Key, property.Value)), logEvent.TraceId ?? default, logEvent.SpanId ?? default);
        }

        public void Dispose() => (jellyfin as IDisposable)?.Dispose();
    }

    /// <summary>Puts "[Sync 14d15dc7] " before a line: the innermost <see cref="LogLabel"/>, else the one for its class.</summary>
    private sealed class Label : ILogEventEnricher {
        public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory) {
            string? label = logEvent.Properties.TryGetValue(LogLabel.Property, out var value) && value is ScalarValue { Value: string set } ? set
                : Source(logEvent) is { } source ? LogLabel.ForClass(source) : null;
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("Label", label == null ? "" : $"[{label}] "));
        }
    }

    /// <summary>
    /// Says once a day, and again after a restart or a clock change, which versions run and which time zone the lines are in.
    /// Serilog's own way to start a file with a header does not work with a shared file.
    /// </summary>
    private sealed class WithHeader(Logger file) : ILogEventSink, IDisposable {
        private static readonly MessageTemplate Header = new MessageTemplateParser()
            .Parse("AniDoki {Version} on Jellyfin {JellyfinVersion}, times are UTC{Offset}");
        private readonly HeaderMoments _moments = new();

        public void Emit(LogEvent logEvent) {
            if (_moments.IsDue(logEvent.Timestamp)) {
                file.Write(new LogEvent(logEvent.Timestamp, LogEventLevel.Information, null, Header, [
                    new LogEventProperty("Version", new ScalarValue(typeof(AniDokiLogFile).Assembly.GetName().Version?.ToString())),
                    new LogEventProperty("JellyfinVersion", new ScalarValue(typeof(IServerApplicationHost).Assembly.GetName().Version?.ToString(3))),
                    new LogEventProperty("Offset", new ScalarValue(logEvent.Timestamp.ToString("zzz", CultureInfo.InvariantCulture))),
                    new LogEventProperty("Label", new ScalarValue(""))
                ]));
            }
            file.Write(logEvent);
        }

        public void Dispose() => file.Dispose();
    }

    /// <summary>When the header is due: on the first line, and on the first after the day or the time zone changed.</summary>
    internal sealed class HeaderMoments {
        private readonly Lock _gate = new();
        private (DateTime Day, TimeSpan Offset)? _last;

        public bool IsDue(DateTimeOffset now) {
            lock (_gate) {
                var moment = (now.Date, now.Offset);
                if (_last == moment)
                    return false;
                _last = moment;
                return true;
            }
        }
    }
}
