using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.AnimeIds;
using jellyfin_anidoki.Auth;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Execution;
using jellyfin_anidoki.Logging;
using jellyfin_anidoki.Matching;
using jellyfin_anidoki.Notifications;
using jellyfin_anidoki.Planning;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Resolution;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki;

public enum SyncUpdateSource { Playback, LegacyManual, ConfirmedManual, ManualSync }

/// <summary>One linked provider's answer for one item, before anything is written.</summary>
/// <param name="Resolution">Null when resolving failed; <paramref name="Failure"/> then says why.</param>
internal sealed record ProviderPass(ITrackerProvider Tracker, Executor Executor, SyncSource Source, SourceResolution? Resolution,
    TrackerFailureException? Failure);

/// <summary>
/// Syncs one watched item to every tracker the user has linked: resolve, plan, re-check, write, record. A provider's
/// failure stops that provider only. The caller must already hold the user's <see cref="SyncExecutionGate"/>.
/// </summary>
public class SyncPipeline {
    private readonly ILogger<SyncPipeline> _logger;
    private readonly TrackerClientFactory _clients;
    private readonly SourceIdResolver _sourceIds;
    private readonly ISourceResolver _resolver;
    private readonly TimeProvider _clock = TimeProvider.System;
    private readonly ILibraryManager _libraryManager;
    private readonly AnimeListIndex _animeListIndex;

    private ArmClient.OfflineDatabaseResponse _apiIds = new();

    internal ArmClient.OfflineDatabaseResponse ResolvedIds => _apiIds;

    /// <summary>Tests set this to substitute an in-memory tracker; production leaves it null so the real client is built.</summary>
    internal Func<ApiName, UserConfig, ITrackerClient>? ClientOverride {
        get => _clients.Override;
        set => _clients.Override = value;
    }

    /// <summary>What a matched season's progress is worked out from. Without it, only the played episode counts.</summary>
    internal ISeasonWatchState? WatchState { get; set; }

    /// <summary>The one linked tracker to sync, or null for every linked tracker. Only manual sync sets it.</summary>
    internal ApiName? OnlyProvider { get; set; }

    /// <summary>What earlier runs of this update did, when it runs again.</summary>
    internal EarlierRuns? Earlier { get; init; }

    /// <summary>Told before a tracker may be written to (false), and when it needs nothing more (true).</summary>
    internal Action<ApiName, bool>? TrackerProgress { get; init; }

    public SyncPipeline(ILibraryManager libraryManager,
        ILoggerFactory loggerFactory,
        IHttpContextAccessor httpContextAccessor,
        IServerApplicationHost serverApplicationHost,
        IHttpClientFactory httpClientFactory,
        ArmClient arm,
        AnimeListSource animeList,
        IMemoryCache memoryCache,
        IAsyncDelayer delayer) {
        _libraryManager = libraryManager;
        _logger = loggerFactory.CreateLogger<SyncPipeline>();
        _clients = new TrackerClientFactory(httpClientFactory, loggerFactory, serverApplicationHost, httpContextAccessor, memoryCache, delayer, _logger);
        _sourceIds = new SourceIdResolver(arm, animeList, _logger);
        _animeListIndex = animeList.Index;
        _resolver = new AutomaticResolver(_logger);
    }

    /// <returns>Whether any tracker was asked about the item; see <see cref="ForEachProvider"/>.</returns>
    internal Task<bool> Run(BaseItem e, Guid userId, bool playedToCompletion, PlaybackOutcomeCollector? collector,
        SyncUpdateSource source, CancellationToken cancellationToken = default) =>
        ForEachProvider(e, userId, playedToCompletion, collector, source, null, async pass => {
            if (pass.Failure is { } failure) {
                pass.Executor.RecordResolutionFailure(failure, pass.Source.SearchTitle ?? "");
                return;
            }

            long started = Stopwatch.GetTimestamp();
            TrackerProgress?.Invoke(pass.Tracker.Name, false);
            await pass.Executor.Execute(pass.Resolution!, cancellationToken);
            if (collector?.Outcomes.Any(outcome => outcome.Provider == pass.Tracker.Name && outcome.Kind is OutcomeKind.Failed or OutcomeKind.Unconfirmed) != true)
                TrackerProgress?.Invoke(pass.Tracker.Name, true);
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("({Provider}) Planned and applied {ItemName} in {ElapsedMs} ms", pass.Tracker.Name, e.Name, LogText.ElapsedMs(started));
        }, cancellationToken);

    /// <summary>
    /// Resolves one item for each linked provider, in link order, and hands each answer to <paramref name="handle"/> before
    /// asking the next provider. <see cref="Run"/> executes the answers; a preview plans them without writing.
    /// </summary>
    /// <param name="skip">Providers not to ask at all this time; nothing is read from them.</param>
    /// <returns>
    /// Whether any tracker was asked about the item: false when nothing was, such as for an item outside the anime
    /// libraries, so a caller pacing its tracker calls need not wait after it.
    /// </returns>
    internal async Task<bool> ForEachProvider(BaseItem e, Guid userId, bool playedToCompletion, PlaybackOutcomeCollector? collector,
        SyncUpdateSource source, Func<ApiName, bool>? skip, Func<ProviderPass, Task> handle, CancellationToken cancellationToken) {
        bool asked = false;
        PlanPolicy policy = source switch {
            SyncUpdateSource.ConfirmedManual => PlanPolicy.ConfirmedManual,
            SyncUpdateSource.ManualSync => PlanPolicy.ManualSync,
            _ => PlanPolicy.Automatic
        };
        if (Plugin.Instance?.StorageError is { } storageError) {
            _logger.LogWarning("Skipping tracker sync because AniDoki storage is unavailable: {StorageError}", storageError);
            return false;
        }

        // SyncProviderFromLocal reuses one instance across series, so anything resolved
        // for the previous item must not leak into this one. Without this, an item that
        // resolves no IDs would be written to the previous item's tracker entry.
        _apiIds = new ArmClient.OfflineDatabaseResponse();

        var video = e as Video;
        UserConfig? userConfig = Plugin.Instance?.PluginConfiguration.UserConfig?.FirstOrDefault(item => item.UserId == userId);
        if (userConfig == null) {
            _logger.LogDebug("User {UserId} has no AniDoki settings; nothing to sync", userId);
            return false;
        }

        if (userConfig.UserApiAuth == null) {
            _logger.LogDebug("User {UserId} has no linked tracker; nothing to sync", userId);
            return false;
        }

        LibraryScope scope = LibraryFilter.Scope(_libraryManager, _animeListIndex, _logger, e);
        if (scope != LibraryScope.Excluded && video is Episode or Movie && playedToCompletion) {
            var syncSource = SyncSource.From(video);
            if (syncSource == null) {
                _logger.LogWarning("{ItemName} has no season or episode number, so it cannot be synced", e.Name);
                return false;
            }
            syncSource = syncSource with { IdsOnly = scope == LibraryScope.IdsOnly };

            long idsStarted = Stopwatch.GetTimestamp();
            SourceIds sourceIds = await _sourceIds.Resolve(syncSource);
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Looked up tracker IDs for {ItemName} in {ElapsedMs} ms", e.Name, LogText.ElapsedMs(idsStarted));
            _apiIds = sourceIds.Ids;
            var rules = new PlanRules(userConfig.PlanToWatchOnly, userConfig.RewatchCompleted, userConfig.AddUnlistedAnime);
            ISourceResolver resolver = new MatchResolver(_resolver, new MatchStore(Plugin.Instance!.Database, _clock), userId,
                Plugin.Instance.PluginConfiguration.applySavedMatches, WatchState,
                source == SyncUpdateSource.ManualSync ? MatchProgressScope.WholeSeason : MatchProgressScope.PlayedEpisode, _logger);
            foreach (UserApiAuth userApiAuth in userConfig.UserApiAuth) {
                if (OnlyProvider is { } only && userApiAuth.Name != only)
                    continue;
                if (skip?.Invoke(userApiAuth.Name) == true || Earlier?.Finished.Contains(userApiAuth.Name) == true)
                    continue;
                _logger.LogDebug("({Provider}) Syncing {ItemName}", userApiAuth.Name, e.Name);
                // continue, not return: an unconfigured provider must not skip the providers after it
                ITrackerClient? client = _clients.Create(userApiAuth.Name, userConfig);
                if (client == null)
                    continue;
                ITrackerProvider tracker = _clients.Adapt(userApiAuth.Name, client);
                var executor = new Executor(tracker, rules, policy, collector, _clock, _logger, new ActionSource(video.Id, syncSource.EpisodeNumber),
                    Earlier?.Unfinished.GetValueOrDefault(userApiAuth.Name));
                SourceResolution resolution;
                long resolveStarted = Stopwatch.GetTimestamp();
                try {
                    resolution = await resolver.Resolve(syncSource, sourceIds, tracker, cancellationToken);
                    if (_logger.IsEnabled(LogLevel.Debug))
                        _logger.LogDebug("({Provider}) Resolved {ItemName} in {ElapsedMs} ms", userApiAuth.Name, e.Name, LogText.ElapsedMs(resolveStarted));
                } catch (TrackerFailureException failure) {
                    // continue, not rethrow: one provider's failure must not stop the providers after it
                    asked = true;
                    await handle(new ProviderPass(tracker, executor, syncSource, null, failure));
                    continue;
                }

                asked = true;
                await handle(new ProviderPass(tracker, executor, syncSource, resolution, null));
            }
        }
        return asked;
    }
}
