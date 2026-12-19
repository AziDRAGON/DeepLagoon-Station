using System.Collections.Generic;
using Content.Server.Chat;
using Content.Server.Chat.Systems;
using Content.Shared._Shitmed.Targeting;
using Content.Shared.Damage;
using Content.Shared.FixedPoint;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Systems;
using Content.Shared.Speech;
using Robust.Shared.GameObjects;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class ArachnidPainTests
{
    private sealed class CryListener : EntitySystem
    {
        public EntityUid Target;
        public readonly List<string> Cries = new();

        public override void Initialize() => SubscribeLocalEvent<SpeechComponent, EmoteEvent>(OnEmote);

        private void OnEmote(EntityUid uid, SpeechComponent component, ref EmoteEvent args)
        {
            if (uid == Target && args.Emote.ID is "PainCry" or "CriticalWhimper")
                Cries.Add(args.Emote.ID);
        }
    }

    [Test]
    public async Task PainUsesPositiveDamagePerHitAndCriticalWhimperIgnoresCooldown()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var mob = entities.SpawnEntity("MobArachnid", map.GridCoords);
            var listener = entities.System<CryListener>();
            listener.Target = mob;
            var damage = entities.System<DamageableSystem>();
            var pain = entities.GetComponent<EmoteOnDamageComponent>(mob);
            var now = pair.Server.ResolveDependency<IGameTiming>().CurTime;
            Assert.That(pain.EmoteChance, Is.EqualTo(0.2f));
            Assert.That(pain.EmoteCooldown, Is.EqualTo(TimeSpan.FromSeconds(7)));

#pragma warning disable RA0002 // Control only the test mob's roll and elapsed cooldown.
            pain.EmoteChance = 1f;
            void Elapsed(TimeSpan duration) => pain.LastEmoteTime = now - duration;
#pragma warning restore RA0002

            Elapsed(pain.EmoteCooldown);
            Apply(("Bloodloss", 16));
            Apply(("Blunt", 14.99), ("Bloodloss", 1));
            Apply(("Blunt", -14.99));
            Apply(("Heat", 8));
            Apply(("Heat", 8));
            Assert.That(listener.Cries, Is.Empty);

            Apply(("Blunt", 8), ("Piercing", 7), ("Heat", -10));
            Assert.That(listener.Cries, Is.EqualTo(new[] { "PainCry" }));
            Assert.That(pain.LastEmoteTime, Is.EqualTo(now));
            Elapsed(pain.EmoteCooldown - TimeSpan.FromTicks(1));
            Apply(("Blunt", 15));
            Assert.That(listener.Cries, Has.Count.EqualTo(1));
            Elapsed(pain.EmoteCooldown);
            Apply(("Blunt", 15));
            Assert.That(listener.Cries, Is.EqualTo(new[] { "PainCry", "PainCry" }));

            var states = entities.System<MobStateSystem>();
            states.ChangeMobState(mob, MobState.Critical);
            states.ChangeMobState(mob, MobState.Critical);
            Assert.That(listener.Cries, Is.EqualTo(new[] { "PainCry", "PainCry", "CriticalWhimper" }));

            void Apply(params (string Type, FixedPoint2 Amount)[] changes)
            {
                var delta = new DamageSpecifier();
                foreach (var (type, amount) in changes)
                    delta.DamageDict.Add(type, amount);
                var applied = damage.TryChangeDamage(mob, delta, ignoreResistances: true, ignoreGlobalModifiers: true,
                    canSever: false, partMultiplier: 0f, targetPart: TargetBodyPart.Torso);
                Assert.That(applied, Is.EqualTo(delta));
            }
        });
        await pair.CleanReturnAsync();
    }
}
