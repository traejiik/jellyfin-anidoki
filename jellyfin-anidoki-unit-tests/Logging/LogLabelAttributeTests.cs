using System.Collections.Generic;
using System.Threading.Tasks;
using jellyfin_anidoki.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Logging;

public class LogLabelAttributeTests {
    [Test]
    public async Task EveryLineOfARequestTakesTheControllersLabelUnlessAnOperationHasItsOwn() {
        var logs = new CapturedLogs();
        ILogger tracker = logs.CreateLogger("jellyfin_anidoki.Trackers.Kitsu.KitsuApiCalls");
        await using var services = new ServiceCollection().AddSingleton<ILoggerFactory>(logs).AddSingleton(typeof(ILogger<>), typeof(Logger<>)).BuildServiceProvider();
        var action = new ActionContext(new DefaultHttpContext { RequestServices = services }, new RouteData(), new ActionDescriptor());
        var context = new ActionExecutingContext(action, [], new Dictionary<string, object?>(), this);

        await new LogLabelAttribute("Popup").OnActionExecutionAsync(context, () => {
            tracker.LogDebug("Read an entry");
            using (tracker.Label("Edit"))
                tracker.LogDebug("Changed an entry");
            return Task.FromResult(new ActionExecutedContext(action, [], this));
        });
        tracker.LogDebug("Read another entry");

        Assert.That(logs.Entries[0].Scope["LogLabel"], Is.EqualTo("Popup"));
        Assert.That(logs.Entries[1].Scope["LogLabel"], Is.EqualTo("Edit"));
        Assert.That(logs.Entries[2].Scope.ContainsKey("LogLabel"), Is.False);
    }
}
