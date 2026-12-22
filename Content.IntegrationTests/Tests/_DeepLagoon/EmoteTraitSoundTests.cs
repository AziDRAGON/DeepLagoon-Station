using System.Collections.Generic;
using System.Linq;
using Content.Client._DeepLagoon.WebUI;
using Content.Client.Chat.UI;
using Content.Server.Body.Components;
using Content.Server.Chat.Systems;
using Content.Server.Cluwne;
using Content.Server.Speech.Components;
using Content.Server.Traits;
using Content.Shared.CCVar;
using Content.Shared.Chat;
using Content.Shared.Chat.Prototypes;
using Content.Shared.Cluwne;
using Content.Shared.Humanoid;
using Content.Shared.Speech;
using Content.Shared.Speech.Components;
using Content.Shared.Traits;
using Content.Shared.Zombies;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Manager;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class EmoteTraitSoundTests
{
    private static readonly string[] TraitIds =
    {
        "HumanEmotes",
        "IpcEmotes",
        "NianEmotes",
        "ResomiEmotes",
        "VoxEmotes",
        "VulpkaninEmotes",
    };

    private static readonly ProtoId<EmotePrototype> HissId = "Hiss";
    private static readonly ProtoId<EmotePrototype> ExtendedBlushId = "ExtendedBlush";

    [Test]
    public async Task ArachnidVoiceEmotesPlayFromShortcutsAndChat()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var server = pair.Server;
        var client = pair.Client;
        var map = await pair.CreateTestMap();
        var entities = server.EntMan;
        EntityUid mob = default;
        await server.WaitPost(() =>
        {
            mob = entities.SpawnEntity("MobArachnid", map.GridCoords);
            server.PlayerMan.SetAttachedEntity(pair.Player!, mob);
        });
        await pair.RunTicksSync(12);

        var actions = new (string Id, string Trigger)[]
        {
            ("Click", "click"), ("Chitter", "chitter"), ("Sigh", "sigh"), ("Whistle", "whistle"),
            ("Scream", "scream"), ("Laugh", "laugh"), ("Crying", "cry"), ("Cough", "cough"),
            ("Yawn", "yawn"), ("Gasp", "gasp"), ("DefaultDeathgasp", "deathgasp"),
            ("ExtendedChoke", "choke"), ("ExtendedGroan", "groan"), ("ExtendedSniff", "sniff"),
            ("ExtendedMedic", "medic"), ("ExtendedMoan", "moan"), ("ExtendedProtect", "protect"),
            ("ExtendedGrumble", "grumble"), ("ExtendedMumble", "mumble"),
            ("ExtendedInhale", "inhale"), ("ExtendedExhale", "exhale"),
        };
        // The isolated server receives the entire shortcut catalog in a single chat rate-limit window.
        await server.WaitPost(() => server.CfgMan.SetCVar(CCVars.ChatRateLimitCount, actions.Length));
        await client.WaitAssertion(() =>
        {
            using var menu = new EmotesMenu();
            var buttons = menu.Children.SelectMany(layer => layer.Children).OfType<EmoteMenuButton>()
                .Select(button => button.ProtoId.Id).ToHashSet();
            var shortcuts = client.EntMan.System<EmoteShortcutSystem>();
            var options = shortcuts.DisplayOptions().Select(option => option.Id).ToHashSet();
            foreach (var (id, _) in actions)
            {
                Assert.That(buttons, Does.Contain(id), "Radial menu");
                Assert.That(options, Does.Contain(id), "Shortcut list");
            }
            Assert.That(shortcuts.CanPlay("PainCry"), Is.False);
            Assert.That(shortcuts.CanPlay("CriticalWhimper"), Is.False);
        });

        var before = new HashSet<EntityUid>();
        foreach (var (id, trigger) in actions)
        {
            await server.WaitPost(() =>
            {
                before.Clear();
                var query = entities.EntityQueryEnumerator<AudioComponent>();
                while (query.MoveNext(out var uid, out _))
                    before.Add(uid);
            });
            await client.WaitAssertion(() =>
                Assert.That(client.EntMan.System<EmoteShortcutSystem>().TryPlay(id), Is.True, id));
            await pair.RunTicksSync(6);
            await server.WaitAssertion(() =>
            {
                var files = new List<string>();
                var query = entities.EntityQueryEnumerator<AudioComponent>();
                while (query.MoveNext(out var uid, out var audio))
                {
                    if (!before.Contains(uid))
                        files.Add(audio.FileName);
                }

                var prototypes = server.ResolveDependency<IPrototypeManager>();
                var voice = entities.GetComponent<VocalComponent>(mob).EmoteSounds!;
                Assert.That(voice.ID, Is.EqualTo("ArachnidPlayer"));
                var expected = voice.Sounds[id];
                Assert.That(files, Has.Count.EqualTo(1), $"Shortcut {id}");
                AssertPlaysSpecifier(prototypes, expected, files[0], id);
                Assert.That(files[0], Does.Contain("/Voice/Arachnid/"), id);

                var chat = entities.System<ChatSystem>();
                var typed = CapturePlayedFiles(entities, () =>
                    chat.TrySendInGameICMessage(mob, trigger, InGameICChatType.Emote, false));
                Assert.That(typed, Has.Count.EqualTo(1), $"Chat {trigger}");
                AssertPlaysSpecifier(prototypes, expected, typed[0], trigger);
            });
        }

        await server.WaitAssertion(() =>
        {
            entities.RemoveComponent<RespiratorComponent>(mob);
            var chat = entities.System<ChatSystem>();
            Assert.That(CapturePlayedFiles(entities, () => chat.TryEmoteWithChat(mob, "Gasp")), Is.Empty);
        });
        await pair.CleanReturnAsync();
    }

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
            var appearanceSystem = entities.System<SharedHumanoidAppearanceSystem>();

            foreach (var traitId in TraitIds)
            {
                var mob = entities.SpawnEntity("MobHuman", map.GridCoords);
                try
                {
                    appearanceSystem.SetSex(mob, Sex.Male);
                    var initialVoice = entities.GetComponent<VocalComponent>(mob).EmoteSounds;
                    var grants = ApplyTrait(entities, factory, serialization, prototypes, mob, traitId);

                    var speech = entities.GetComponent<SpeechComponent>(mob);
                    var vocal = entities.GetComponent<VocalComponent>(mob);
                    Assert.That(vocal.EmoteSounds, Is.Not.Null, traitId);
                    if (traitId != "HumanEmotes")
                        Assert.That(vocal.EmoteSounds, Is.SameAs(initialVoice),
                            $"{traitId} must not replace the native voice set");
                    else
                        Assert.That(vocal.EmoteSounds!.ID, Is.EqualTo("MaleHuman"),
                            "HumanEmotes must refresh the voice set through TraitModifyComponent");

                    Assert.That(grants.Emotes, Is.Not.Empty, traitId);
                    if (grants.Sounds == null)
                    {
                        Assert.That(entities.HasComponent<TraitEmoteSoundsComponent>(mob), Is.False,
                            $"{traitId} has no trait sound collections and must not add the fallback component");
                    }
                    else
                    {
                        var traitSounds = entities.GetComponent<TraitEmoteSoundsComponent>(mob);
                        Assert.That(traitSounds.Sounds[Sex.Male].Keys, Is.EquivalentTo(grants.Emotes),
                            $"{traitId} must map every granted emote to its collection");
                    }

                    foreach (var emoteId in grants.Emotes)
                    {
                        var emote = prototypes.Index<EmotePrototype>(emoteId);
                        Assert.That(speech.AllowedEmotes, Does.Contain(emoteId), $"{traitId}: {emoteId}");
                        Assert.That(speech.AllowedEmotes.Count(id => id == emoteId), Is.EqualTo(1),
                            $"{traitId}: duplicate AllowedEmotes entry for {emoteId}");

                        var expected = traitId == "HumanEmotes"
                            ? vocal.EmoteSounds!.Sounds[emoteId]
                            : GetTraitSound(prototypes, traitId, emoteId, Sex.Male);
                        var playedFile = CaptureSingleSound(entities, () =>
                            chat.TryPlayEmoteSound(mob, vocal.EmoteSounds, emote));
                        AssertPlaysSpecifier(prototypes, expected, playedFile, $"{traitId}: {emoteId}");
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

    [Test]
    public async Task TraitFallbackOverridesNativeVoiceButNotSpecializedFallback()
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

            // A trait-granted emote sound overrides the native voice set for the same emote
            // (Vox trait Chitter instead of Moth native Chitter).
            var moth = entities.SpawnEntity("MobMoth", map.GridCoords);
            try
            {
                var initialVoice = entities.GetComponent<VocalComponent>(moth).EmoteSounds;
                Assert.That(initialVoice, Is.Not.Null);
                ApplyTrait(entities, factory, serialization, prototypes, moth, "VoxEmotes");

                var vocal = entities.GetComponent<VocalComponent>(moth);
                var nativeVoice = vocal.EmoteSounds;
                Assert.That(nativeVoice, Is.SameAs(initialVoice));
                Assert.That(nativeVoice!.Sounds.ContainsKey("Chitter"), Is.True,
                    "MobMoth must define its native Chitter sound");

                var nativeChitterFiles = GetSoundFiles(prototypes, nativeVoice.Sounds["Chitter"]);
                var traitChitterFiles = GetSoundFiles(prototypes,
                    GetTraitSound(prototypes, "VoxEmotes", "Chitter", Sex.Male));
                Assert.That(nativeChitterFiles, Is.Not.EquivalentTo(traitChitterFiles),
                    "Test requires distinct Moth and Vox Chitter sounds");

                var playedFile = CaptureSingleSound(entities, () =>
                    chat.TryPlayEmoteSound(moth, nativeVoice, "Chitter"));
                Assert.That(traitChitterFiles, Does.Contain(playedFile),
                    "Vox trait Chitter must win over the Moth native voice set");
                Assert.That(nativeChitterFiles, Does.Not.Contain(playedFile),
                    "Moth native Chitter must not override the Vox trait collection");

                // Emotes without a trait binding still use the native voice set.
                var nativeScreamFiles = GetSoundFiles(prototypes, nativeVoice.Sounds["Scream"]);
                var nativeScream = CaptureSingleSound(entities, () =>
                    chat.TryPlayEmoteSound(moth, nativeVoice, "Scream"));
                Assert.That(nativeScreamFiles, Does.Contain(nativeScream),
                    "Emotes without a trait binding must keep the native voice set");
            }
            finally
            {
                entities.DeleteEntity(moth);
            }

            // Zombie and Cluwne emit their own fallback sounds even when the mob has trait sounds
            // for the same emote (and even when the emote prototype defines its own sound).
            foreach (var specializedId in new[] { "Zombie", "Cluwne" })
            {
                var mob = entities.SpawnEntity("MobHuman", map.GridCoords);
                try
                {
                    ApplyTrait(entities, factory, serialization, prototypes, mob, "IpcEmotes");
                    ApplyTrait(entities, factory, serialization, prototypes, mob, "VoxEmotes");

                    var fallbackProto = prototypes.Index<EmoteSoundsPrototype>(specializedId);
                    if (specializedId == "Zombie")
                    {
                        var zombie = entities.AddComponent<ZombieComponent>(mob);
                        zombie.EmoteSoundsId = null;
                        zombie.EmoteSounds = fallbackProto;
                    }
                    else
                    {
                        var cluwne = entities.AddComponent<CluwneComponent>(mob);
                        cluwne.EmoteSoundsId = null;
                        cluwne.GiggleRandomChance = 0f;
                        cluwne.KnockChance = 0f;
                        entities.System<CluwneSystem>().EmoteSounds = fallbackProto;
                    }

                    Assert.That(fallbackProto.FallbackSound, Is.Not.Null,
                        $"{specializedId} must define a fallback sound");
                    var fallbackFiles = GetSoundFiles(prototypes, fallbackProto.FallbackSound!);

                    // Beep is provided by the IPC trait; Hiss is provided by the Vox trait and has an emote-level sound.
                    foreach (var emoteId in new[] { "Beep", "Hiss" })
                    {
                        var playedFile = CapturePlayedFiles(entities, () =>
                            chat.TryEmoteWithoutChat(mob, emoteId, ignoreActionBlocker: true));
                        Assert.That(playedFile, Has.Count.EqualTo(1),
                            $"{specializedId}: {emoteId} must play exactly one sound");
                        Assert.That(fallbackFiles, Does.Contain(playedFile[0]),
                            $"{specializedId}: {emoteId} must use the specialized fallback sound");
                    }
                }
                finally
                {
                    if (specializedId == "Cluwne")
                        entities.System<CluwneSystem>().EmoteSounds = null;
                    entities.DeleteEntity(mob);
                }
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task TraitFallbackBeatsEmotePrototypeSoundButKeepsGenericEmoteSound()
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
            var appearanceSystem = entities.System<SharedHumanoidAppearanceSystem>();

            // Vox Hiss and Vulpkanin Growl also exist on the emote prototypes themselves (Felinid sounds),
            // but the trait collection must win for a mob that has the trait.
            foreach (var (traitId, emoteId, traitSex, protectedCollectionId) in new[]
                     {
                         ("VoxEmotes", "Hiss", Sex.Male, "FelinidHisses"),
                         ("VulpkaninEmotes", "Growl", Sex.Male, "FelinidGrowls"),
                     })
            {
                var mob = entities.SpawnEntity("MobHuman", map.GridCoords);
                try
                {
                    appearanceSystem.SetSex(mob, traitSex);
                    ApplyTrait(entities, factory, serialization, prototypes, mob, traitId);
                    var vocal = entities.GetComponent<VocalComponent>(mob);
                    var expected = GetTraitSound(prototypes, traitId, emoteId, traitSex);
                    var protectedFiles = GetSoundFiles(prototypes, new SoundCollectionSpecifier(protectedCollectionId));

                    var playedFile = CaptureSingleSound(entities, () =>
                        chat.TryPlayEmoteSound(mob, vocal.EmoteSounds, emoteId));
                    AssertPlaysSpecifier(prototypes, expected, playedFile, $"{traitId}: {emoteId}");
                    Assert.That(protectedFiles, Does.Not.Contain(playedFile),
                        $"{traitId}: {emoteId} must not fall back to the emote prototype's {protectedCollectionId}");
                }
                finally
                {
                    entities.DeleteEntity(mob);
                }
            }

            // A trait without sound collections (TajaranEmotes) still relies on the emote prototype sound.
            var tajaranMob = entities.SpawnEntity("MobHuman", map.GridCoords);
            try
            {
                ApplyTrait(entities, factory, serialization, prototypes, tajaranMob, "TajaranEmotes");
                var vocal = entities.GetComponent<VocalComponent>(tajaranMob);
                var hiss = prototypes.Index<EmotePrototype>(HissId);
                Assert.That(entities.HasComponent<TraitEmoteSoundsComponent>(tajaranMob), Is.False);
                Assert.That(hiss.Sound, Is.Not.Null);

                var playedFile = CaptureSingleSound(entities, () =>
                    chat.TryPlayEmoteSound(tajaranMob, vocal.EmoteSounds, hiss));
                AssertPlaysSpecifier(prototypes, hiss.Sound!, playedFile, "Tajaran Hiss");
            }
            finally
            {
                entities.DeleteEntity(tajaranMob);
            }

            // An emote with no sound anywhere does not play anything.
            var silentMob = entities.SpawnEntity("MobHuman", map.GridCoords);
            try
            {
                var vocal = entities.GetComponent<VocalComponent>(silentMob);
                var silentEmote = prototypes.Index<EmotePrototype>(ExtendedBlushId);
                Assert.That(silentEmote.Sound, Is.Null);
                Assert.That(silentEmote.MaleSound, Is.Null);
                Assert.That(silentEmote.FemaleSound, Is.Null);

                var playedFiles = CapturePlayedFiles(entities, () =>
                {
                    Assert.That(chat.TryPlayEmoteSound(silentMob, vocal.EmoteSounds, silentEmote),
                        Is.False, "An emote without any sound must not report playback");
                });
                Assert.That(playedFiles, Is.Empty);
            }
            finally
            {
                entities.DeleteEntity(silentMob);
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task TraitSoundsRespectSexFallbackAndFirstTraitBinding()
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
            var appearanceSystem = entities.System<SharedHumanoidAppearanceSystem>();

            foreach (var sex in new[] { Sex.Male, Sex.Female, Sex.Unsexed })
            {
                var mob = entities.SpawnEntity("MobHuman", map.GridCoords);
                try
                {
                    appearanceSystem.SetSex(mob, sex);
                    var grants = ApplyTrait(entities, factory, serialization, prototypes, mob, "VulpkaninEmotes");
                    var vocal = entities.GetComponent<VocalComponent>(mob);

                    var expectedCollection = sex switch
                    {
                        Sex.Female => "FemaleVulpkanin",
                        _ => "MaleVulpkanin",
                    };
                    var traitSounds = entities.GetComponent<TraitEmoteSoundsComponent>(mob);
                    Assert.That(traitSounds.Sounds[sex].Values.Select(id => id.Id).Distinct(),
                        Is.EquivalentTo(new[] { expectedCollection }),
                        $"VulpkaninEmotes must select {expectedCollection} for {sex}");

                    foreach (var emoteId in grants.Emotes)
                    {
                        var playedFile = CaptureSingleSound(entities, () =>
                            chat.TryPlayEmoteSound(mob, vocal.EmoteSounds, emoteId));
                        AssertPlaysSpecifier(prototypes,
                            GetTraitSound(prototypes, "VulpkaninEmotes", emoteId, sex),
                            playedFile,
                            $"VulpkaninEmotes {sex}: {emoteId}");
                    }

                    var changed = sex == Sex.Female ? Sex.Male : Sex.Female;
                    appearanceSystem.SetSex(mob, changed);
                    var growl = CaptureSingleSound(entities, () =>
                        chat.TryPlayEmoteSound(mob, vocal.EmoteSounds, "Growl"));
                    AssertPlaysSpecifier(prototypes, GetTraitSound(prototypes, "VulpkaninEmotes", "Growl", changed),
                        growl, $"Voice after changing from {sex} to {changed}");
                }
                finally
                {
                    entities.DeleteEntity(mob);
                }
            }

            // Overlapping trait bindings keep the first applied trait's collection.
            foreach (var (firstTrait, secondTrait, expectedCollection) in new[]
                     {
                         ("NianEmotes", "VoxEmotes", "UnisexMoth"),
                         ("VoxEmotes", "NianEmotes", "UnisexVox"),
                     })
            {
                var mob = entities.SpawnEntity("MobHuman", map.GridCoords);
                try
                {
                    ApplyTrait(entities, factory, serialization, prototypes, mob, firstTrait);
                    ApplyTrait(entities, factory, serialization, prototypes, mob, secondTrait);
                    ApplyTrait(entities, factory, serialization, prototypes, mob, firstTrait);

                    var speech = entities.GetComponent<SpeechComponent>(mob);
                    var vocal = entities.GetComponent<VocalComponent>(mob);
                    var traitSounds = entities.GetComponent<TraitEmoteSoundsComponent>(mob);
                    Assert.That(traitSounds.Sounds[Sex.Male]["Chitter"].Id, Is.EqualTo(expectedCollection));
                    Assert.That(speech.AllowedEmotes.Count(id => id.Id == "Chitter"), Is.EqualTo(1));

                    var expected = GetTraitSound(prototypes, firstTrait, "Chitter", Sex.Male);
                    var playedFile = CaptureSingleSound(entities, () =>
                        chat.TryPlayEmoteSound(mob, vocal.EmoteSounds, "Chitter"));
                    AssertPlaysSpecifier(prototypes, expected, playedFile,
                        $"{firstTrait} then {secondTrait}: Chitter");
                }
                finally
                {
                    entities.DeleteEntity(mob);
                }
            }

            // TraitAddEmotes registers sounds even when Speech is missing, using the Unsexed fallback
            // when the entity also has no HumanoidAppearance.
            var noSpeech = entities.SpawnEntity(null, map.GridCoords);
            try
            {
                ApplyTrait(entities, factory, serialization, prototypes, noSpeech, "VulpkaninEmotes");
                Assert.That(entities.HasComponent<SpeechComponent>(noSpeech), Is.False);
                var traitSounds = entities.GetComponent<TraitEmoteSoundsComponent>(noSpeech);
                Assert.That(traitSounds.Sounds[Sex.Unsexed].Values.Select(id => id.Id).Distinct(),
                    Is.EquivalentTo(new[] { "MaleVulpkanin" }));

                var playedFile = CaptureSingleSound(entities, () =>
                    chat.TryPlayEmoteSound(noSpeech, null, "Bark"));
                AssertPlaysSpecifier(prototypes,
                    GetTraitSound(prototypes, "VulpkaninEmotes", "Bark", Sex.Unsexed),
                    playedFile,
                    "Unsexed trait fallback without Speech");
            }
            finally
            {
                entities.DeleteEntity(noSpeech);
            }

            // HumanEmotes refreshes a non-human mob's voice set through TraitModifyComponent.
            var moth = entities.SpawnEntity("MobMoth", map.GridCoords);
            try
            {
                appearanceSystem.SetSex(moth, Sex.Female);
                var initialVoice = entities.GetComponent<VocalComponent>(moth).EmoteSounds;
                ApplyTrait(entities, factory, serialization, prototypes, moth, "HumanEmotes");

                var vocal = entities.GetComponent<VocalComponent>(moth);
                var speech = entities.GetComponent<SpeechComponent>(moth);
                var appearance = entities.GetComponent<HumanoidAppearanceComponent>(moth);
                var expectedVoiceId = appearance.Sex == Sex.Female ? "FemaleHuman" : "MaleHuman";

                Assert.That(vocal.EmoteSounds, Is.Not.Null);
                Assert.That(vocal.EmoteSounds, Is.Not.SameAs(initialVoice));
                Assert.That(vocal.EmoteSounds!.ID, Is.EqualTo(expectedVoiceId));
                Assert.That(speech.AllowedEmotes, Does.Contain("Belch"));

                var playedFile = CaptureSingleSound(entities, () =>
                    chat.TryPlayEmoteSound(moth, vocal.EmoteSounds, "Scream"));
                AssertPlaysSpecifier(prototypes, vocal.EmoteSounds.Sounds["Scream"], playedFile,
                    "HumanEmotes refreshed Scream");
            }
            finally
            {
                entities.DeleteEntity(moth);
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task TraitEmotesRespectEmotePermissions()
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

            var mob = entities.SpawnEntity("MobHuman", map.GridCoords);
            try
            {
                var speech = entities.GetComponent<SpeechComponent>(mob);
                Assert.That(speech.AllowedEmotes, Does.Not.Contain("Beep"));
                Assert.That(speech.AllowedEmotes, Does.Not.Contain("Hiss"));

                // Restricted (whitelist) and unavailable-by-default emotes stay blocked without the trait.
                Assert.That(CapturePlayedFiles(entities, () =>
                    chat.TryEmoteWithChat(mob, "Beep", ignoreActionBlocker: true)), Is.Empty);
                Assert.That(CapturePlayedFiles(entities, () =>
                    chat.TryEmoteWithChat(mob, "Hiss", ignoreActionBlocker: true)), Is.Empty);

                ApplyTrait(entities, factory, serialization, prototypes, mob, "IpcEmotes");
                ApplyTrait(entities, factory, serialization, prototypes, mob, "TajaranEmotes");
                speech = entities.GetComponent<SpeechComponent>(mob);
                Assert.That(speech.AllowedEmotes, Does.Contain("Beep"));
                Assert.That(speech.AllowedEmotes, Does.Contain("Hiss"));

                // AllowedEmotes lets the trait bypass the emote whitelist/availability checks.
                var beepFiles = CapturePlayedFiles(entities, () =>
                    chat.TryEmoteWithChat(mob, "Beep", ignoreActionBlocker: true));
                Assert.That(beepFiles, Has.Count.EqualTo(1));
                AssertPlaysSpecifier(prototypes, GetTraitSound(prototypes, "IpcEmotes", "Beep", Sex.Male),
                    beepFiles[0], "IPC Beep");

                var hissFiles = CapturePlayedFiles(entities, () =>
                    chat.TryEmoteWithChat(mob, "Hiss", ignoreActionBlocker: true));
                Assert.That(hissFiles, Has.Count.EqualTo(1));
                var hiss = prototypes.Index<EmotePrototype>(HissId);
                Assert.That(hiss.Sound, Is.Not.Null);
                AssertPlaysSpecifier(prototypes, hiss.Sound!, hissFiles[0], "Tajaran Hiss");
            }
            finally
            {
                entities.DeleteEntity(mob);
            }
        });
        await pair.CleanReturnAsync();
    }

    private static TraitAddEmotes ApplyTrait(
        IEntityManager entities,
        IComponentFactory factory,
        ISerializationManager serialization,
        IPrototypeManager prototypes,
        EntityUid mob,
        string traitId)
    {
        var trait = prototypes.Index<TraitPrototype>(traitId);
        foreach (var function in trait.Functions)
            function.OnPlayerSpawn(mob, factory, entities, serialization);

        return trait.Functions.OfType<TraitAddEmotes>().Single();
    }

    private static SoundSpecifier GetTraitSound(
        IPrototypeManager prototypes,
        string traitId,
        string emoteId,
        Sex sex)
    {
        var trait = prototypes.Index<TraitPrototype>(traitId);
        var grants = trait.Functions.OfType<TraitAddEmotes>().Single();
        Assert.That(grants.Sounds, Is.Not.Null, $"{traitId} must define sound collections");

        if (!grants.Sounds.TryGetValue(sex, out var soundsId) &&
            !grants.Sounds.TryGetValue(Sex.Unsexed, out soundsId))
        {
            Assert.Fail($"{traitId}: no sound collection for {sex} or Unsexed");
        }

        var sounds = prototypes.Index<EmoteSoundsPrototype>(soundsId);
        Assert.That(sounds.Sounds.TryGetValue(emoteId, out var sound), Is.True,
            $"{traitId} ({sex}): missing emote sound {emoteId}");
        return sound!;
    }

    private static IReadOnlyList<string> GetSoundFiles(
        IPrototypeManager prototypes,
        SoundSpecifier specifier)
    {
        switch (specifier)
        {
            case SoundPathSpecifier path:
                return new[] { path.Path.ToString() };
            case SoundCollectionSpecifier { Collection: not null } collection:
                return prototypes.Index<SoundCollectionPrototype>(collection.Collection.Value)
                    .PickFiles
                    .Select(path => path.ToString())
                    .ToArray();
            default:
                Assert.Fail($"Unsupported sound specifier {specifier.GetType().Name}");
                return Array.Empty<string>();
        }
    }

    private static void AssertPlaysSpecifier(
        IPrototypeManager prototypes,
        SoundSpecifier expected,
        string playedFile,
        string message)
    {
        var expectedFiles = GetSoundFiles(prototypes, expected);
        Assert.That(expectedFiles, Does.Contain(playedFile),
            $"{message}: expected one of [{string.Join(", ", expectedFiles)}], but played {playedFile}");
    }

    private static string CaptureSingleSound(IEntityManager entities, Func<bool> play)
    {
        var playedFiles = CapturePlayedFiles(entities, () =>
            Assert.That(play(), Is.True, "Expected the emote sound to play"));
        Assert.That(playedFiles, Has.Count.EqualTo(1), "Expected exactly one emote sound to play");
        return playedFiles[0];
    }

    private static List<string> CapturePlayedFiles(IEntityManager entities, Action action)
    {
        var before = new HashSet<EntityUid>();
        var beforeQuery = entities.EntityQueryEnumerator<AudioComponent>();
        while (beforeQuery.MoveNext(out var uid, out _))
            before.Add(uid);

        action();

        var played = new List<string>();
        var afterQuery = entities.EntityQueryEnumerator<AudioComponent>();
        while (afterQuery.MoveNext(out var uid, out var audio))
        {
            if (!before.Contains(uid))
                played.Add(audio.FileName);
        }

        return played;
    }
}
