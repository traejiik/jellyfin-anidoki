using System;
using System.Linq;
using System.Threading.Tasks;
using jellyfin_anidoki.Settings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace jellyfin_anidoki.Notifications;

[ApiController, Route("AniDoki/user/events"), Authorize]
public sealed class NotificationController(NotificationEventStore store, AuthenticatedSessionResolver resolver) : ControllerBase {
    [HttpGet]
    public async Task<ActionResult<NotificationReadResponse>> Read([FromQuery] string? cursor = null) {
        Response.Headers.CacheControl = "no-store";
        var resolved = await resolver.Resolve(HttpContext);
        if (resolved.Identity == null)
            return resolved.FailureStatus == 401 ? Unauthorized() : Forbid();
        var identity = resolved.Identity;
        var configuration = Plugin.Instance?.PluginConfiguration;
        var enabled = NotificationPermission.ShowToasts(configuration, configuration?.UserConfig?.FirstOrDefault(c => c.UserId == identity.UserId));
        return store.Read(identity.UserId, identity.SessionId, cursor, enabled) with {
            DisplaySeconds = MessageTiming.NotificationSeconds(Plugin.Instance?.PluginConfiguration),
            UserPages = ConfigHelper.UserPagesEnabled(),
            SettingsPage = UserPages.Available
        };
    }
}
