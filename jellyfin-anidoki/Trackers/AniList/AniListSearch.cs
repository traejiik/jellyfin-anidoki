using System.Collections.Generic;
using System.Text.Json.Serialization;
using jellyfin_anidoki.Progress;
using jellyfin_anidoki.Trackers.Mal;

namespace jellyfin_anidoki.Trackers.AniList;

public class AniListSearch {
    public class PageInfo {
        [JsonPropertyName("total")] public int Total { get; set; }

        [JsonPropertyName("perPage")] public int PerPage { get; set; }

        [JsonPropertyName("currentPage")] public int CurrentPage { get; set; }

        [JsonPropertyName("lastPage")] public int LastPage { get; set; }

        [JsonPropertyName("hasNextPage")] public bool HasNextPage { get; set; }
    }

    public class Title {
        [JsonPropertyName("romaji")] public string? Romaji { get; set; }

        [JsonPropertyName("english")] public string? English { get; set; }

        [JsonPropertyName("native")] public string? Native { get; set; }

        [JsonPropertyName("userPreferred")] public string? UserPreferred { get; set; }
    }

    public class MediaEdge {
        [JsonPropertyName("relationType")]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public MediaRelation RelationType { get; set; }

        [JsonPropertyName("node")] public Media? Media { get; set; }
    }

    /// <summary>
    /// Relations.
    /// </summary>
    public class MediaConnection {
        [JsonPropertyName("edges")] public List<MediaEdge>? Media { get; set; }
    }

    public class MediaListEntry {
        [JsonConverter(typeof(JsonStringEnumConverter))]
        [JsonPropertyName("status")]
        public MediaListStatus MediaListStatus { get; set; }

        [JsonPropertyName("progress")] public int Progress { get; set; }

        [JsonPropertyName("repeat")] public int RepeatCount { get; set; }

        /// <summary>The score on the 100-point scale (the read asks for POINT_100); 0 when unrated.</summary>
        [JsonPropertyName("score")] public double? Score { get; set; }

        [JsonPropertyName("startedAt")] public FuzzyDate? StartedAt { get; set; }

        [JsonPropertyName("completedAt")] public FuzzyDate? CompletedAt { get; set; }
    }

    public class FuzzyDate {
        [JsonPropertyName("day")] public int? Day { get; set; }

        [JsonPropertyName("month")] public int? Month { get; set; }

        [JsonPropertyName("year")] public int? Year { get; set; }
    }

    public class AiringSchedule {
        [JsonPropertyName("airingAt")] public long AiringAt { get; set; }
    }

    public class CoverImage {
        [JsonPropertyName("medium")] public string? Medium { get; set; }
    }

    public class Media {
        [JsonPropertyName("coverImage")] public CoverImage? Cover { get; set; }
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("nextAiringEpisode")] public AiringSchedule? NextAiringEpisode { get; set; }
        [JsonPropertyName("id")] public int Id { get; set; }

        [JsonPropertyName("idMal")] public int? IdMal { get; set; }

        [JsonPropertyName("title")] public Title? Title { get; set; }

        [JsonPropertyName("synonyms")] public List<string>? Synonyms { get; set; }

        [JsonPropertyName("episodes")] public int? Episodes { get; set; }

        [JsonPropertyName("mediaListEntry")] public MediaListEntry? MediaListEntry { get; set; }

        [JsonPropertyName("relations")] public MediaConnection? Relations { get; set; }

        [JsonConverter(typeof(JsonStringEnumConverter))]
        [JsonPropertyName("status")]
        public AiringStatus Status { get; set; }

        [JsonPropertyName("siteUrl")]
        public string? SiteUrl { get; set; }

        [JsonPropertyName("isAdult")] public bool IsAdult { get; set; }
    }

    public class Page {
        [JsonPropertyName("pageInfo")] public PageInfo? PageInfo { get; set; }

        [JsonPropertyName("media")] public List<Media>? Media { get; set; }
    }

    public class AniListSearchData {
        [JsonPropertyName("Page")] public Page? Page { get; set; }
    }

    public class AniListSearchMedia {
        [JsonPropertyName("data")] public AniListSearchData? Data { get; set; }
    }

    public enum MediaRelation {
        Adaptation,
        Prequel,
        Sequel,
        Parent,
        Side_Story,
        Character,
        Summary,
        Alternative,
        Spin_Off,
        Other,
        Source,
        Compilation,
        Contains
    }

    public enum MediaListStatus {
        Current,
        Planning,
        Completed,
        Dropped,
        Paused,
        Repeating
    }

    public enum AiringStatus {
        FINISHED,
        RELEASING,
        NOT_YET_RELEASED,
        CANCELLED,
        HIATUS
    }
}
