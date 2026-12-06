using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace jellyfin_anidoki.Settings;

/// <summary>
/// Refuses a settings save from a page served by another build, or from one too old to say (Phase 8 D5), with 409 and
/// a message the page shows. It never resets a setting the old page does not know.
/// </summary>
public sealed class CurrentPageAttribute : ActionFilterAttribute {
    public override void OnActionExecuting(ActionExecutingContext context) {
        if (IsCurrent(context.HttpContext.Request))
            return;
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        context.Result = new ObjectResult(new { message = PageBuild.OutdatedMessage, code = "page-outdated" }) {
            StatusCode = StatusCodes.Status409Conflict
        };
    }

    internal static bool IsCurrent(HttpRequest request) =>
        request.Headers.TryGetValue(PageBuild.Header, out var sent) && sent.Count == 1 && sent[0] == PageBuild.Current;
}
