using System.Linq;
using Content.Server.Chat.Systems;
using Content.Server.Traits;
using Content.Shared.Chat.Prototypes;
using Content.Shared.Speech;
using Content.Shared.Speech.Components;
using Content.Shared.Traits;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Manager;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class EmoteTraitSoundTests
{
    [Test]
    public async Task MannerismEmotesHavePlayableFallbackSounds()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
            var factory = pair.Server.ResolveDependency<IComponentFactory>();
            var serialization = pair.Server.ResolveDependency<ISerializationManager>();
            var chat = entities.System<ChatSystem>();

            foreach (var traitId in new[]
                     {
                         "HumanEmotes", "IpcEmotes", "NianEmotes",
                         "ResomiEmotes", "VoxEmotes", "VulpkaninEmotes",
                     })
            {
                var trait = prototypes.Index<TraitPrototype>(traitId);
                var mob = entities.SpawnEntity("MobHuman", map.GridCoords);
                try
                {
                    var initialVoice = entities.GetComponent<VocalComponent>(mob).EmoteSounds;
                    foreach (var function in trait.Functions)
                        function.OnPlayerSpawn(mob, factory, entities, serialization);

                    var speech = entities.GetComponent<SpeechComponent>(mob);
                    var vocal = entities.GetComponent<VocalComponent>(mob);
                    Assert.That(vocal.EmoteSounds, Is.Not.Null, traitId);
                    if (traitId != "HumanEmotes")
                        Assert.That(vocal.EmoteSounds, Is.SameAs(initialVoice),
                            $"{traitId} must not replace the native voice set");

                    var grants = trait.Functions.OfType<TraitAddEmotes>().Single();
                    Assert.That(grants.Emotes, Is.Not.Empty, traitId);
                    foreach (var emoteId in grants.Emotes)
                    {
                        var emote = prototypes.Index<EmotePrototype>(emoteId);
                        Assert.That(speech.AllowedEmotes, Does.Contain(emoteId), $"{traitId}: {emoteId}");
                        Assert.That(chat.TryPlayEmoteSound(mob, vocal.EmoteSounds, emote), Is.True,
                            $"{traitId}: {emoteId} has no playable sound");
                    }
                }
                finally
                {
                    entities.DeleteEntity(mob);
                }
            }
        });
        await pair.CleanReturnAsync();
    }
}
