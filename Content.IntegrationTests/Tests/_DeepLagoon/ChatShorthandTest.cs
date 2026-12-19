using Content.Server.Chat.Managers;
using Content.Shared.CCVar;
using Robust.Shared.Localization;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class ChatShorthandTest
{
    [Test]
    public async Task ShorthandsKeepBoundariesPunctuationAndLastEmote()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        await server.WaitAssertion(() =>
        {
            var speaker = server.EntMan.SpawnAttachedTo("MobHuman", map.GridCoords);
            var sanitizer = server.ResolveDependency<IChatSanitizationManager>();
            var loc = server.ResolveDependency<ILocalizationManager>();
            server.CfgMan.SetCVar(CCVars.ChatSanitizerEnabled, true);
            Assert.That(sanitizer.TrySanitizeEmoteShorthands("LoL! Hello :) o/", speaker, out var text, out var emote), Is.True);
            Assert.That(text, Is.EqualTo("Hello"));
            Assert.That(emote, Is.EqualTo(loc.GetString("chatsan-waves", ("ent", speaker))));
            Assert.That(sanitizer.TrySanitizeEmoteShorthands("lollipop alol :)", speaker, out text, out emote), Is.True);
            Assert.That(text, Is.EqualTo("lollipop alol"));
            Assert.That(emote, Is.EqualTo(loc.GetString("chatsan-smiles", ("ent", speaker))));
            Assert.That(sanitizer.TrySanitizeEmoteShorthands("hello", speaker, out text, out emote), Is.False);
            Assert.That(text, Is.EqualTo("hello"));
            Assert.That(emote, Is.Null);
            server.CfgMan.SetCVar(CCVars.ChatSanitizerEnabled, false);
            Assert.That(sanitizer.TrySanitizeEmoteShorthands("lol", speaker, out text, out _), Is.False);
            Assert.That(text, Is.EqualTo("lol"));
            server.EntMan.DeleteEntity(speaker);
        });
        await pair.CleanReturnAsync();
    }
}
