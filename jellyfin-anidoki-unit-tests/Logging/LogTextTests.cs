using System;
using jellyfin_anidoki.Logging;
using NUnit.Framework;

namespace jellyfin_anidoki_unit_tests.Logging;

[TestFixture]
public class LogTextTests {
    [Test]
    public void AShortBodyIsKeptWhole() => Assert.That(LogText.Truncate("{\"error\":\"not_found\"}"), Is.EqualTo("{\"error\":\"not_found\"}"));

    [Test]
    public void ALongBodyIsCutTo400CharactersAndMarked() {
        string cut = LogText.Truncate(new string('x', 401));

        Assert.That(cut, Is.EqualTo(new string('x', 400) + "..."));
    }

    [Test]
    public void NoBodyIsEmpty() => Assert.That(LogText.Truncate(null), Is.EqualTo(""));

    [TestCase(0, "0:00")]
    [TestCase(63, "1:03")]
    [TestCase(1352, "22:32")]
    [TestCase(3725, "1:02:05")]
    public void APositionReadsLikeAPlayer(int seconds, string expected) =>
        Assert.That(LogText.Position(TimeSpan.FromSeconds(seconds).Ticks), Is.EqualTo(expected));

    [Test]
    public void AnUnknownPositionSaysSo() => Assert.That(LogText.Position(null), Is.EqualTo("an unknown position"));

    [TestCase(40, "0.1 s")]
    [TestCase(846, "0.8 s")]
    [TestCase(7112, "7.1 s")]
    [TestCase(62400, "62 s")]
    public void ADurationIsInSeconds(int milliseconds, string expected) =>
        Assert.That(LogText.Duration(milliseconds), Is.EqualTo(expected));

    [Test]
    public void AJsonBodyIsStackedUnderTheLine() =>
        Assert.That(LogText.Body("{\"error\":{\"title\":\"é\"}}"), Is.EqualTo("\n{\n  \"error\": {\n    \"title\": \"é\"\n  }\n}"));

    [TestCase("<html>\n<body>Bad gateway</body></html>", " <html> <body>Bad gateway</body></html>")]
    [TestCase("", " nothing")]
    [TestCase(null, " nothing")]
    public void AnyOtherBodyStaysOnTheLine(string? body, string expected) => Assert.That(LogText.Body(body), Is.EqualTo(expected));

    [TestCase("https://kitsu.app/api/edge/library-entries/123?include=anime", "library-entries/123")]
    [TestCase("https://api.myanimelist.net/v2/anime/21/my_list_status", "anime/21/my_list_status")]
    [TestCase("https://graphql.anilist.co", "graphql.anilist.co")]
    [TestCase("not a url", "an invalid address")]
    public void AnAddressIsItsEndWithoutTheQuery(string url, string expected) => Assert.That(LogText.Address(url), Is.EqualTo(expected));

    [Test]
    public void AStackedBodyIsCutToo() {
        string cut = LogText.Body($"{{\"text\":\"{new string('x', 900)}\"}}");

        Assert.That(cut, Does.StartWith("\n{\n  \"text\": \"xxx").And.EndsWith("..."));
        Assert.That(cut, Has.Length.EqualTo(LogText.MaxBodyLength + 4));
    }
}
