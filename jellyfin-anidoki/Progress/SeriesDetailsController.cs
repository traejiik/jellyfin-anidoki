using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Logging;
using jellyfin_anidoki.Matching;
using jellyfin_anidoki.Settings;
using jellyfin_anidoki.Trackers;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace jellyfin_anidoki.Progress;

[ApiController]
[Route("AniDoki/user/progress/series/{itemId:guid}")]
[Authorize]
[MatchErrors]
[LogLabel("Popup")]
public sealed class SeriesDetailsController(IUserManager users, SeriesDetails details) : ControllerBase {
    /// <summary>
    /// The Related section of a season row. Each <c>entry</c> is <c>Provider:EntryId</c>, one per tracker, in the order the
    /// relations are merged; with none, AniList's relations are read without signing in.
    /// </summary>
    [HttpGet("related")]
    public async Task<ActionResult<RelatedView>> ReadRelated(Guid itemId, [FromQuery] string? sourceKey,
        [FromQuery(Name = "entry")] string[]? entries, CancellationToken cancellationToken) {
        if (!ConfigHelper.UserPagesEnabled())
            return NotFound();
        if (users.GetUser(User, null)?.Id is not { } userId)
            return Unauthorized();
        var requests = new List<RelatedRequest>();
        foreach (string value in entries ?? []) {
            if (ParseEntry(value) is not { } request || requests.Any(other => other.Provider == request.Provider))
                return BadRequest("Each entry must be Provider:EntryId, one per tracker.");
            requests.Add(request);
        }
        if (details.Select(itemId, userId, sourceKey) is not { } source)
            return NotFound();
        if (requests.Any(request => !details.Linked(userId, request.Provider)))
            return UnprocessableEntity("The tracker is not linked.");
        var view = await details.Related(source, userId, requests, SeriesProgressController.ApplySavedMatches, cancellationToken);
        return view == null ? NotFound() : Ok(view);
    }

    private static RelatedRequest? ParseEntry(string? value) {
        int separator = value?.LastIndexOf(':') ?? -1;
        if (value == null || separator <= 0)
            return null;
        string name = value[..separator];
        // The provider is spelled exactly as its ApiName value; a number or another casing is not a name.
        if (!Enum.TryParse(name, ignoreCase: false, out ApiName provider) || !Enum.IsDefined(provider) || provider.ToString() != name)
            return null;
        return int.TryParse(value[(separator + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int entryId)
            ? new RelatedRequest(provider, entryId) : null;
    }

    [HttpGet("airing")]
    public async Task<ActionResult<AiringView>> ReadAiring(Guid itemId, [FromQuery] string? sourceKey, [FromQuery] int? aniListEntryId,
        CancellationToken cancellationToken) {
        if (!ConfigHelper.UserPagesEnabled())
            return NotFound();
        if (users.GetUser(User, null)?.Id is not { } userId)
            return Unauthorized();
        if (details.Select(itemId, userId, sourceKey) is not { } source)
            return NotFound();
        var view = await details.Airing(source, userId, aniListEntryId, SeriesProgressController.ApplySavedMatches, cancellationToken);
        return view == null ? NotFound() : Ok(view);
    }
}
