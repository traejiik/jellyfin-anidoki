using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace jellyfin_anidoki.Logging;

/// <summary>
/// Labels what a controller's requests write to the log, whichever class writes it. An operation that a request starts has
/// its own label, which wins.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class LogLabelAttribute(string label) : ActionFilterAttribute {
    public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next) {
        using IDisposable? scope = context.HttpContext.RequestServices.GetRequiredService<ILogger<LogLabelAttribute>>().Label(label);
        await next();
    }
}
