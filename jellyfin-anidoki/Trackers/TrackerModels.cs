using System;
using System.Collections.Generic;
using jellyfin_anidoki.Trackers.Mal;

namespace jellyfin_anidoki.Trackers;

/// <summary>
/// A list status, the same for every provider. A rewatch in progress is <see cref="Completed"/> with
/// <see cref="ListState.Rewatching"/> set, whatever the provider calls it.
/// </summary>
public enum TrackerStatus { Watching, Completed, OnHold, Dropped, PlanToWatch }

public enum MediaKind { Series, Movie }

public enum RelationKind { Sequel, Prequel, SideStory, AlternativeVersion, AlternativeSetting, Other }

public enum RewatchTransition { None, Start, Continue, Finish, Stop }

/// <summary>Tracker IDs resolved for one Jellyfin item.</summary>
public sealed record ResolvedIds(int? AniList, int? Mal, int? Kitsu, int? AniDb);

/// <summary>What a provider that resolves by cross IDs (Simkl) needs to read and write the entry again.</summary>
public sealed record CrossReference(ResolvedIds Ids, string Title, MediaKind Kind);

public sealed record EntryRef(ApiName Provider, int Id, string? AlternativeId, CrossReference? Lookup = null);

/// <summary>
/// The user's list state. <see cref="RewatchCount"/> is null when the provider does not report it; <see cref="Score"/> is
/// 1–100 (see <see cref="ScoreScale"/>), null when unrated or the provider has no score.
/// </summary>
public sealed record ListState(TrackerStatus Status, int Progress, bool Rewatching, int? RewatchCount, int? Score = null,
    TrackerDate? StartedOn = null, TrackerDate? FinishedOn = null);

/// <summary>
/// An entry as read. <see cref="TotalEpisodes"/> is 0 when unknown; <see cref="List"/> is null when it is not on the list;
/// <see cref="Titles"/> is null when the provider returned none.
/// </summary>
public sealed record EntryState(EntryRef Entry, int TotalEpisodes, ListState? List, DateTimeOffset ReadAt, EntryTitles? Titles = null);

public sealed record EntryTitles(string? Main, string? English, string? Japanese, IReadOnlyList<string> Synonyms);

public sealed record EntryCandidate(EntryRef Entry, EntryTitles Titles, int TotalEpisodes);

/// <summary>
/// A related entry as one provider lists it. <see cref="MalId"/> is the related anime's MyAnimeList ID when the read gave
/// one at no extra cost (MAL, Shikimori and Annict IDs, AniList's <c>idMal</c>), null otherwise.
/// </summary>
public sealed record EntryRelation(RelationKind Kind, EntryRef Entry, string? Title = null, string? CoverUrl = null, int? MalId = null);

/// <summary>
/// What should be true after a write. Start and Continue leave a rewatch in progress at
/// <see cref="Progress"/>. Finish completes it and counts it once by default. Stop clears the flag
/// and applies the selected status. <see cref="RewatchCount"/> overrides the resulting count when supplied. <see cref="Score"/> (1–100) sets the list score and <see cref="ClearScore"/>
/// removes it; with neither, the score is left as it is and no score is sent.
/// </summary>
public sealed record EntryChange(int Progress, TrackerStatus Status, RewatchTransition Rewatch = RewatchTransition.None,
    DateTime? StartDate = null, DateTime? EndDate = null, int? Score = null, bool ClearScore = false, TrackerDateEdit? DateEdit = null,
    int? RewatchCount = null);

public sealed record TrackerDateEdit(DateOnly? StartedOn = null, DateOnly? FinishedOn = null,
    bool ClearStartedOn = false, bool ClearFinishedOn = false);

/// <summary>
/// What the provider acknowledged. <see cref="Complete"/> is false when a multi-call write stopped part way, or when a score
/// was sent and not confirmed. <see cref="Score"/> is the confirmed score, null when none was confirmed or it was cleared.
/// </summary>
public sealed record WriteReceipt(int? Progress, TrackerStatus? Status, bool? Rewatching, int? RewatchCount, bool Complete, int? Score = null);
