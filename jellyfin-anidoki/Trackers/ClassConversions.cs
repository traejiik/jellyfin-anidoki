using System;
using System.Collections.Generic;
using System.Linq;
using jellyfin_anidoki.Trackers.AniList;
using jellyfin_anidoki.Trackers.Annict;
using jellyfin_anidoki.Trackers.Kitsu;
using jellyfin_anidoki.Trackers.Mal;
using jellyfin_anidoki.Trackers.Shikimori;
using jellyfin_anidoki.Trackers.Simkl;

namespace jellyfin_anidoki.Trackers;

public class ClassConversions {
    public static Anime ConvertAniListAnime(AniListSearch.Media aniListAnime) {
        Anime anime = new Anime {
            Id = aniListAnime.Id,
            MalId = aniListAnime.IdMal,
            MainPicture = aniListAnime.Cover?.Medium is { } cover ? new MainPicture { Medium = cover } : null,
            NumEpisodes = aniListAnime.Episodes ?? 0,
            Title = aniListAnime.Title?.English,
            AlternativeTitles = new AlternativeTitles {
                En = aniListAnime.Title?.English,
                Ja = aniListAnime.Title?.Native,
                // A missing romaji or user-preferred title is left out, as the list conversion does.
                Synonyms = new[] { aniListAnime.Title?.Romaji, aniListAnime.Title?.UserPreferred }.OfType<string>().ToList()
            },
        };

        if (aniListAnime.MediaListEntry != null) {
            anime.MyListStatus = new MyListStatus {
                NumEpisodesWatched = aniListAnime.MediaListEntry.Progress,
                IsRewatching = aniListAnime.MediaListEntry.MediaListStatus == AniListSearch.MediaListStatus.Repeating,
                StartedOn = AniListTrackerClient.CalendarDate(aniListAnime.MediaListEntry.StartedAt),
                FinishedOn = AniListTrackerClient.CalendarDate(aniListAnime.MediaListEntry.CompletedAt)
            };
            anime.MyListStatus.RewatchCount = aniListAnime.MediaListEntry.RepeatCount;
            anime.MyListStatus.ScoreRaw = aniListAnime.MediaListEntry.Score is double score && score > 0
                ? (int)Math.Round(score, MidpointRounding.AwayFromZero) : null;

            switch (aniListAnime.MediaListEntry.MediaListStatus) {
                case AniListSearch.MediaListStatus.Current:
                    anime.MyListStatus.Status = Status.Watching;
                    break;
                case AniListSearch.MediaListStatus.Completed:
                    anime.MyListStatus.Status = Status.Completed;
                    break;
                case AniListSearch.MediaListStatus.Repeating:
                    anime.MyListStatus.Status = Status.Rewatching;
                    break;
                case AniListSearch.MediaListStatus.Dropped:
                    anime.MyListStatus.Status = Status.Dropped;
                    break;
                case AniListSearch.MediaListStatus.Paused:
                    anime.MyListStatus.Status = Status.On_hold;
                    break;
                case AniListSearch.MediaListStatus.Planning:
                    anime.MyListStatus.Status = Status.Plan_to_watch;
                    break;
            }
        }

        anime.RelatedAnime = new List<RelatedAnime>();
        if (aniListAnime.Relations != null)
            foreach (AniListSearch.MediaEdge relation in aniListAnime.Relations.Media ?? []) {
                if (relation.Media is not { } relatedMedia || relatedMedia.Type == "MANGA")
                    continue;
                RelatedAnime relatedAnime = new RelatedAnime {
                    Anime = ConvertAniListAnime(relatedMedia)
                };

                switch (relation.RelationType) {
                    case AniListSearch.MediaRelation.Sequel:
                        relatedAnime.RelationType = RelationType.Sequel;
                        break;
                    case AniListSearch.MediaRelation.Prequel:
                        relatedAnime.RelationType = RelationType.Prequel;
                        break;
                    case AniListSearch.MediaRelation.Side_Story:
                        relatedAnime.RelationType = RelationType.Side_Story;
                        break;
                    case AniListSearch.MediaRelation.Alternative:
                        relatedAnime.RelationType = RelationType.Alternative_Setting;
                        break;
                }

                anime.RelatedAnime.Add(relatedAnime);
            }

        return anime;
    }

    public static Anime ConvertKitsuAnime(KitsuSearch.KitsuAnime kitsuAnime) {
        // An anime without attributes is a malformed reply and stays a failed read; the titles inside them may be missing.
        KitsuSearch.Attributes attributes = kitsuAnime.Attributes!;
        Anime anime = new Anime {
            Id = kitsuAnime.Id,
            MainPicture = attributes.Poster?.Small is { } cover ? new MainPicture { Medium = cover } : null,
            Title = attributes.Titles?.English,
            NumEpisodes = attributes.EpisodeCount ?? 0,
            AlternativeTitles = new AlternativeTitles {
                En = attributes.Titles?.EnJp,
                Ja = attributes.Titles?.Japanese,
                // A missing slug or canonical title is left out.
                Synonyms = new[] { attributes.Slug, attributes.CanonicalTitle }.OfType<string>().ToList()
            },
        };

        if (attributes.EpisodeCount != null) {
            anime.NumEpisodes = attributes.EpisodeCount.Value;
        }

        anime.AlternativeTitles.Synonyms.AddRange(attributes.AbbreviatedTitles ?? []);

        if (kitsuAnime.RelatedAnime != null && kitsuAnime.RelatedAnime.Count > 0) {
            foreach (KitsuSearch.KitsuAnime relatedAnime in kitsuAnime.RelatedAnime) {
                RelatedAnime convertedRelatedAnime = new RelatedAnime {
                    Anime = ClassConversions.ConvertKitsuAnime(relatedAnime)
                };

                switch (relatedAnime.RelationType) {
                    case KitsuMediaRelationship.RelationType.sequel:
                        convertedRelatedAnime.RelationType = RelationType.Sequel;
                        break;
                    case KitsuMediaRelationship.RelationType.prequel:
                        convertedRelatedAnime.RelationType = RelationType.Prequel;
                        break;
                    case KitsuMediaRelationship.RelationType.side_story:
                    case KitsuMediaRelationship.RelationType.full_story:
                    case KitsuMediaRelationship.RelationType.parent_story:
                        convertedRelatedAnime.RelationType = RelationType.Side_Story;
                        break;
                    case KitsuMediaRelationship.RelationType.alternative_setting:
                        convertedRelatedAnime.RelationType = RelationType.Alternative_Setting;
                        break;
                    case KitsuMediaRelationship.RelationType.alternative_version:
                        convertedRelatedAnime.RelationType = RelationType.Alternative_Version;
                        break;
                    case KitsuMediaRelationship.RelationType.spinoff:
                    case KitsuMediaRelationship.RelationType.adaptation:
                        convertedRelatedAnime.RelationType = RelationType.Spin_Off;
                        break;
                    default:
                        convertedRelatedAnime.RelationType = RelationType.Other;
                        break;
                }

                if (anime.RelatedAnime == null) {
                    anime.RelatedAnime = new List<RelatedAnime> { convertedRelatedAnime };
                } else {
                    anime.RelatedAnime.Add(convertedRelatedAnime);
                }
            }
        }

        return anime;
    }

    public static Anime ConvertAnnictAnime(AnnictSearch.AnnictAnime annictAnime) {
        Anime anime = new Anime {
            AlternativeId = annictAnime.Id,
            Id = int.TryParse(annictAnime.MalAnimeId, out int id) ? id : -1,
            Title = annictAnime.TitleEn,
            NumEpisodes = annictAnime.NumberOfEpisodes,
            MyListStatus = annictAnime.ViewerStatusState == AnnictSearch.AnnictMediaStatus.No_state ? null : new MyListStatus()
        };
        if (anime.MyListStatus is { } listStatus) {
            switch (annictAnime.ViewerStatusState) {
                case AnnictSearch.AnnictMediaStatus.Watching:
                    listStatus.Status = Status.Watching;
                    break;
                case AnnictSearch.AnnictMediaStatus.Watched:
                    listStatus.Status = Status.Completed;
                    break;
                case AnnictSearch.AnnictMediaStatus.On_hold:
                    listStatus.Status = Status.On_hold;
                    break;
                case AnnictSearch.AnnictMediaStatus.Stop_watching:
                    listStatus.Status = Status.Dropped;
                    break;
                case AnnictSearch.AnnictMediaStatus.Wanna_watch:
                    listStatus.Status = Status.Plan_to_watch;
                    break;
            }
        }

        return anime;
    }

    public static MalApiCalls.User ConvertUser(int id, string? name) {
        return new MalApiCalls.User {
            Id = id,
            Name = name
        };
    }

    public static Anime ConvertShikimoriAnime(ShikimoriAnime shikimoriAnime) {
        Anime anime = new Anime {
            AlternativeId = shikimoriAnime.Id,
            Id = int.TryParse(shikimoriAnime.MalId ?? "", out int id) ? id : -1,
            Title = shikimoriAnime.Name,
            NumEpisodes = shikimoriAnime.Episodes,
            AlternativeTitles = new AlternativeTitles {
                En = shikimoriAnime.English,
                Ja = shikimoriAnime.Japanese,
                Synonyms = (shikimoriAnime.Synonyms ?? []).ToList(),
            },
        };

        if (shikimoriAnime.Russian != null) {
            anime.AlternativeTitles.Synonyms.Add(shikimoriAnime.Russian);
        }

        if (shikimoriAnime.UserRate != null) {
            var userRate = shikimoriAnime.UserRate;
            anime.MyListStatus = new MyListStatus {
                NumEpisodesWatched = userRate.Episodes,
                IsRewatching = userRate.Status is ShikimoriUserRate.StatusEnum.rewatching,
                RewatchCount = userRate.Rewatches,
                ScoreRaw = userRate.Score is > 0 and <= 10 ? userRate.Score * 10 : null,
            };
            switch (userRate.Status) {
                case ShikimoriUserRate.StatusEnum.completed:
                    anime.MyListStatus.Status = Status.Completed;
                    break;
                case ShikimoriUserRate.StatusEnum.watching:
                    anime.MyListStatus.Status = Status.Watching;
                    break;
                case ShikimoriUserRate.StatusEnum.rewatching:
                    anime.MyListStatus.Status = Status.Rewatching;
                    break;
                case ShikimoriUserRate.StatusEnum.dropped:
                    anime.MyListStatus.Status = Status.Dropped;
                    break;
                case ShikimoriUserRate.StatusEnum.on_hold:
                    anime.MyListStatus.Status = Status.On_hold;
                    break;
                case ShikimoriUserRate.StatusEnum.planned:
                    anime.MyListStatus.Status = Status.Plan_to_watch;
                    break;
            }
        }

        if (shikimoriAnime.Related != null) {
            anime.RelatedAnime = new List<RelatedAnime>();
            foreach (ShikimoriRelated shikimoriRelated in shikimoriAnime.Related) {
                if (shikimoriRelated.Anime is not { } relatedShikimoriAnime)
                    continue;
                RelationType? convertedAnimeRelationType = null;
                switch (shikimoriRelated.RelationEnum) {
                    case ShikimoriRelation.Sequel:
                        convertedAnimeRelationType = RelationType.Sequel;
                        break;
                    case ShikimoriRelation.Prequel:
                        convertedAnimeRelationType = RelationType.Prequel;
                        break;
                    case ShikimoriRelation.Sidestory:
                        convertedAnimeRelationType = RelationType.Side_Story;
                        break;
                    case ShikimoriRelation.Alternativeversion:
                        convertedAnimeRelationType = RelationType.Alternative_Version;
                        break;
                }

                RelatedAnime relatedAnime = new RelatedAnime {
                    Anime = ConvertShikimoriAnime(relatedShikimoriAnime),
                };
                if (convertedAnimeRelationType != null) {
                    relatedAnime.RelationType = convertedAnimeRelationType.Value;
                }

                anime.RelatedAnime.Add(relatedAnime);
            }
        }

        return anime;
    }

    public static Anime ConvertSimklAnime(SimklExtendedMedia simklExtendedMedia, SimklUserEntry? simklUserEntry = null) {
        Anime anime = new Anime {
            Title = simklExtendedMedia.Title,
            AlternativeTitles = new AlternativeTitles {
                En = simklExtendedMedia.EnTitle,
                // Alternative titles are optional: an anime without them has no synonyms, and a title without a name is left out.
                // A detail read that fails or cannot be read never gets here; the client returns no anime for it.
                Synonyms = (simklExtendedMedia.AllTitles ?? []).Select(altTitle => altTitle.Name).OfType<string>().ToList()
            },
        };

        if (simklExtendedMedia.EnTitle != null) {
            anime.AlternativeTitles.En = simklExtendedMedia.EnTitle;
        }

        if (simklExtendedMedia.TotalEpisodes != null) {
            anime.NumEpisodes = simklExtendedMedia.TotalEpisodes.Value;
        }

        if (simklUserEntry != null) {
            anime.MyListStatus = new MyListStatus {
                NumEpisodesWatched = simklUserEntry.WatchedEpisodesCount,
                IsRewatching = false, // simkl does not support rewatching at the moment
                RewatchCount = 0,
                ScoreRaw = simklUserEntry.UserRating is > 0 and <= 10 ? simklUserEntry.UserRating * 10 : null
            };

            switch (simklUserEntry.Status) {
                case SimklStatus.watching:
                    anime.MyListStatus.Status = Status.Watching;
                    break;
                case SimklStatus.plantowatch:
                    anime.MyListStatus.Status = Status.Plan_to_watch;
                    break;
                case SimklStatus.hold:
                    anime.MyListStatus.Status = Status.On_hold;
                    break;
                case SimklStatus.completed:
                    anime.MyListStatus.Status = Status.Completed;
                    break;
                case SimklStatus.dropped:
                    anime.MyListStatus.Status = Status.Dropped;
                    break;
            }
        }

        return anime;
    }
}
