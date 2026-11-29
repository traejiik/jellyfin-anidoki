using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Execution;
using jellyfin_anidoki.Logging;
using jellyfin_anidoki.Matching;
using jellyfin_anidoki.Operations;
using jellyfin_anidoki.Resolution;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Preview;

/// <summary>
/// Works out what a Jellyfin → Trackers manual sync would change, and changes nothing. It walks the same seasons as
/// <see cref="SyncProviderFromLocal"/>, resolves them through the same pipeline, plans with <see cref="Executor.Plan"/>
/// (which never calls <see cref="ITrackerProvider.Apply"/>), and stores one row per target. Runs inside an operation,
/// which already holds the user's sync gate.
/// </summary>
public sealed class OutboundPreview(
    IUserManager userManager,
    ILibraryManager libraryManager,
    ILoggerFactory loggerFactory,
    IHttpClientFactory httpClientFactory,
    IServerApplicationHost serverApplicationHost,
    IHttpContextAccessor httpContextAccessor,
    ArmClient arm,
    AnimeListSource animeList,
    IMemoryCache memoryCache,
    IAsyncDelayer delayer,
    MatchStore matches,
    PreviewStore rows,
    ISeasonWatchState watchState,
    Guid userId) {
    private readonly ILogger<OutboundPreview> _logger = loggerFactory.CreateLogger<OutboundPreview>();

    /// <summary>Tests set this to substitute an in-memory tracker; production leaves it null so the real client is built.</summary>
    internal Func<ApiName, UserConfig, ITrackerClient>? ClientOverride { get; set; }

    /// <summary>The one linked tracker to preview, or null for every linked tracker.</summary>
    internal ApiName? OnlyProvider { get; set; }

    public Task Run(OperationContext operation) =>
        PreviewEpisodes(LatestWatchedEpisodes.For(userId, userManager, libraryManager, _logger), operation);

    internal async Task PreviewEpisodes(IReadOnlyList<Episode> targets, OperationContext operation) {
        var pipeline = new SyncPipeline(libraryManager, loggerFactory, httpContextAccessor, serverApplicationHost, httpClientFactory,
            arm, animeList, memoryCache, delayer) {
            ClientOverride = ClientOverride,
            WatchState = watchState,
            OnlyProvider = OnlyProvider
        };
        bool applySavedMatches = Plugin.Instance?.PluginConfiguration.applySavedMatches ?? false;
        // A tracker that refuses us or rate-limits us will not answer the next season either.
        var stopped = new HashSet<ApiName>();
        var tally = new Dictionary<PreviewRowKind, int>();
        int sequence = 0;
        bool incomplete = false;
        operation.ReportProgress(0, targets.Count);
        for (int i = 0; i < targets.Count; i++) {
            if (operation.CancellationToken.IsCancellationRequested) {
                operation.Message = Cancelled(i, targets.Count);
                operation.CancellationToken.ThrowIfCancellationRequested();
            }
            Episode episode = targets[i];
            if (SyncHelper.MediaShouldBeIgnored(episode)) {
                _logger.LogDebug("Ignoring {ItemName}; it carries the ignore tag", episode.Name);
            } else {
                long seasonStarted = Stopwatch.GetTimestamp();
                // A season that throws may have reached a tracker, so it is paced like one that did.
                bool asked = true;
                try {
                    asked = await pipeline.ForEachProvider(episode, userId, true, null, SyncUpdateSource.ManualSync, stopped.Contains, async pass => {
                        foreach (PreviewRow row in await RowsFor(pass, applySavedMatches, operation.CancellationToken)) {
                            rows.Add(operation.OperationId, row with { Seq = sequence++ });
                            tally[row.Kind] = tally.GetValueOrDefault(row.Kind) + 1;
                            if (row is { Kind: PreviewRowKind.Failed, Reason: "unauthorized" or "rate-limited" })
                                stopped.Add(row.Provider);
                        }
                    }, operation.CancellationToken);
                } catch (OperationCanceledException) when (operation.CancellationToken.IsCancellationRequested) {
                    operation.Message = Cancelled(i, targets.Count);
                    throw;
                } catch (Exception e) {
                    incomplete = true;
                    _logger.LogError(e, "Could not preview {SeriesName} season {SeasonNumber}", episode.SeriesName, episode.ParentIndexNumber);
                }
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("Previewed {SeriesName} season {SeasonNumber} in {ElapsedMs} ms", episode.SeriesName, episode.ParentIndexNumber, LogText.ElapsedMs(seasonStarted));
                // Only a season that asked a tracker counts toward its rate limits.
                if (asked && i < targets.Count - 1) {
                    long waitStarted = Stopwatch.GetTimestamp();
                    await delayer.Delay(TimeSpan.FromSeconds(2));
                    if (_logger.IsEnabled(LogLevel.Debug))
                        _logger.LogDebug("Waited {ElapsedMs} ms before the next season", LogText.ElapsedMs(waitStarted));
                }
            }
            operation.ReportProgress(i + 1, targets.Count);
        }
        operation.Result = incomplete ? OperationState.Partial : OperationState.Succeeded;
        operation.Message = $"Previewed {Seasons(targets.Count)}: {tally.GetValueOrDefault(PreviewRowKind.Change)} to change, " +
            $"{tally.GetValueOrDefault(PreviewRowKind.Reduction)} that would lower progress. Nothing was written." +
            (incomplete ? " Some seasons could not be previewed; see the Jellyfin log." : "");
    }

    private async Task<IReadOnlyList<PreviewRow>> RowsFor(ProviderPass pass, bool applySavedMatches, CancellationToken cancellationToken) {
        // Whether the library holds anything after the episode being synced; a file of several episodes counts to its last.
        int reached = pass.Source.Item is Episode { IndexNumberEnd: int end } ? end : pass.Source.EpisodeNumber;
        bool libraryHasMore = watchState.LastEpisode(pass.Source, userId) is not int last || last > reached;
        // D4: what an apply re-checks. The effective match is read here, not taken from the targets, so a match that
        // existed while applySavedMatches was off is recorded too.
        var season = new PreviewSeason(pass.Tracker.Name, pass.Source,
            matches.GetEffective(userId, pass.Tracker.Name, pass.Source.SourceKey, true)?.RecordedRevision, applySavedMatches,
            WatchedFingerprint.Of(watchState.Watched(pass.Source, userId).Select(episode => episode.Number)),
            libraryHasMore);
        if (pass.Failure is { } failure)
            return [season.FromOutcome(pass.Executor.ResolutionFailureOutcome(failure, pass.Source.SearchTitle))];

        SourceResolution resolution = pass.Resolution!;
        long started = Stopwatch.GetTimestamp();
        IReadOnlyList<PlanStep> steps = await pass.Executor.Plan(resolution, cancellationToken);
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("({Provider}) Planned {ItemName} in {ElapsedMs} ms", pass.Tracker.Name, pass.Source.Item.Name, LogText.ElapsedMs(started));
        var result = steps.Select(step => step switch {
            PlannedTarget planned => season.FromTarget(planned, pass.Tracker.Capabilities),
            PlannedOutcome outcome => season.FromOutcome(outcome),
            _ => throw new ArgumentOutOfRangeException(nameof(pass), step, "Unknown plan step.")
        }).ToList();
        bool stoppedEarly = steps.Count > 0 && steps[^1] is PlannedOutcome { StopsProvider: true };
        if (resolution is Unresolved { Record: null } silent && !stoppedEarly)
            result.Add(season.Silent(silent));
        return result;
    }

    private static string Cancelled(int done, int total) =>
        $"Cancelled after {done} of {Seasons(total)}. Rows found so far are kept, but this preview can no longer be applied.";

    private static string Seasons(int count) => count == 1 ? "1 season" : $"{count} seasons";
}
