using System.Net;
using NUnit.Framework;

namespace DeepLagoon.AccountService.Tests;

public sealed partial class AccountServiceTests
{
    private Task<(HttpStatusCode Status, System.Text.Json.JsonElement Body)> Lookup(object body, string? token = null)
        => Call("discord_lookup", body, token ?? _settings.WhitelistToken);

    [Test]
    public async Task DiscordLookupUsesExactCaseInsensitiveCurrentLinkWithoutGameProcess()
    {
        var result = await Lookup(new { username = "  pLaYeR  " });
        Assert.That(result.Status, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(result.Body.GetProperty("discord_id").GetString(), Is.EqualTo(Target));
        Assert.That(result.Body.GetProperty("username").GetString(), Is.EqualTo("Player"));
        Assert.That(result.Body.GetProperty("uid").GetGuid(), Is.EqualTo(_user));
        foreach (var name in new[] { "Play", "%", "Player' OR 1=1 --", "Unknown" })
            Assert.That((await Lookup(new { username = name })).Status, Is.EqualTo(HttpStatusCode.NotFound));
        Links("DELETE FROM discord_links WHERE discord_id=$id", ("$id", Target));
        Links("INSERT INTO discord_link_history VALUES($id,$uid)", ("$id", Target), ("$uid", _user.ToString()));
        Assert.That((await Lookup(new { username = "Player" })).Status, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task DiscordLookupRejectsAmbiguousNamesInvalidInputAndWrongScope()
    {
        Links("INSERT INTO discord_links VALUES('1554164947804487799',$uid,'PLAYER')", ("$uid", _other.ToString()));
        var result = await Lookup(new { username = "player" });
        Assert.That(result.Status, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That(result.Body.GetProperty("error").GetString(), Is.EqualTo("ambiguous_username"));
        foreach (var name in new string?[] { null, "", "  ", "x\nx", new string('a', 65) })
            Assert.That((await Lookup(new { username = name })).Status, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Lookup(new { username = "Player" }, _settings.CoinToken)).Status, Is.EqualTo(HttpStatusCode.Unauthorized));
    }
}
