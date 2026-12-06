using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using jellyfin_anidoki.Notifications.Discord;
using jellyfin_anidoki.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Settings;

/// <summary>Phase 8 D5: a settings page from another build, or from before pages said their build, cannot save.</summary>
[TestFixture]
public class CurrentPageTests {
    private static ActionExecutingContext Request(string? build) {
        var http = new DefaultHttpContext();
        if (build != null)
            http.Request.Headers[PageBuild.Header] = build;
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        return new ActionExecutingContext(action, new List<IFilterMetadata>(), new Dictionary<string, object?>(), new object());
    }

    [Test]
    public void APageOfThisBuildSaves() {
        var context = Request(PageBuild.Current);
        new CurrentPageAttribute().OnActionExecuting(context);
        Assert.That(context.Result, Is.Null);
    }

    [TestCase(null, Description = "a page from before 2.3.1 sends no build")]
    [TestCase("0123456789abcdef0123456789abcdef", Description = "a page of another build")]
    [TestCase("", Description = "an empty header")]
    public void AnOutdatedPageIsAskedToReload(string? build) {
        var context = Request(build);
        new CurrentPageAttribute().OnActionExecuting(context);
        var result = (ObjectResult)context.Result!;
        Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Status409Conflict));
        string json = System.Text.Json.JsonSerializer.Serialize(result.Value);
        Assert.That(json, Does.Contain("AniD\\u014Dki was updated. Reload this page to see the new settings."));
        Assert.That(json, Does.Contain("\"code\":\"page-outdated\""));
    }

    [Test]
    public void TheBuildIsThisAssemblysAndNotTheToken() =>
        Assert.That(PageBuild.Current, Does.Match("^[0-9a-f]{32}$"));

    private static bool Checked(System.Type controller, string action) =>
        controller.GetMethods().Single(method => method.Name == action).GetCustomAttribute<CurrentPageAttribute>() != null;

    [Test]
    public void EverySettingsSaveChecksThePage() {
        Assert.That(Checked(typeof(SettingsController), nameof(SettingsController.UpdateConfigurationUser)), Is.True, "user preferences");
        Assert.That(Checked(typeof(DiscordNotificationController), nameof(DiscordNotificationController.Save)), Is.True, "Discord");
        Assert.That(Checked(typeof(PagesController), nameof(PagesController.CheckPage)), Is.True, "the admin page, before Jellyfin's save");
        Assert.That(Checked(typeof(SettingsController), nameof(SettingsController.GetConfigurationUser)), Is.False, "reads are never refused");
    }
}
