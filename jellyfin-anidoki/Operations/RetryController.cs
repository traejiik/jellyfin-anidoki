using System;
using System.Text.Json.Serialization;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Playback;
using jellyfin_anidoki.Settings;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;

namespace jellyfin_anidoki.Operations;

public sealed record RetryStarted([property: JsonPropertyName("operationId")] Guid OperationId);

/// <param name="Reason"><see cref="RetryRun.Running"/>, <see cref="RetryRun.RateLimited"/> or <see cref="RetryRun.Gone"/>.</param>
/// <param name="UntilUtc">For a rate-limited tracker: when the queued retry runs.</param>
public sealed record RetryRefused(
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("untilUtc")] DateTimeOffset? UntilUtc);

/// <summary>
/// Phase 8 D9: Retry now, from a Retrying line in the user's own History. A user runs their own queued retries (an admin
/// anyone's, as with the other <c>AniDoki/user</c> routes); off with the user pages, like History.
/// </summary>
[ApiController]
[Route("AniDoki")]
public sealed class RetryController(RetryWorker worker, IUserManager userManager) : ControllerBase {
    [Authorize]
    [HttpPost("user/retries/{retryId:guid}/run")]
    public ActionResult<RetryStarted> RunNow(Guid retryId, [FromQuery] Guid user) {
        if (!ConfigHelper.UserPagesEnabled())
            return NotFound();
        if (userManager.GetUser(User, user) is not { } jellyfinUser)
            return Forbid();
        Response.Headers.CacheControl = "no-store";
        RetryRun run;
        try {
            run = worker.RunNow(retryId, jellyfinUser.Id);
        } catch (Exception error) when (error is InvalidOperationException or SqliteException) {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new StorageUnavailable(true, error.Message));
        }
        return run switch {
            RetryRun.Started started => Accepted(new RetryStarted(started.OperationId)),
            RetryRun.Refused refused => Conflict(new RetryRefused(refused.Reason, refused.UntilUtc)),
            RetryRun.Forbidden => Forbid(),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, "The retry was not started.")
        };
    }
}
