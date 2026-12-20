using Content.Server.Mood;
using Content.Shared.Damage;
using Content.Shared.FixedPoint;
using Content.Shared.Mood;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class CombatAdrenalineTests
{
    [Test]
    public async Task OnlyRecentCombatDamageCountsAndExhaustionBlocksRetrigger()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        EntityUid human = default;

        void Hit(FixedPoint2 damage, DamageableSystem.DamageOriginFlag? origin = null)
        {
            var delta = new DamageSpecifier { DamageDict = { ["Blunt"] = damage } };
            entities.EventBus.RaiseLocalEvent(human, new DamageChangedEvent(
                entities.GetComponent<DamageableComponent>(human), delta, false, null, originFlag: origin));
        }

        await pair.Server.WaitAssertion(() =>
        {
            human = entities.SpawnEntity("MobHuman", map.GridCoords);
            // The test grid is in vacuum. Keep environmental damage out of the scripted burst.
            entities.System<SharedMapSystem>().SetPaused(map.MapId, true);
            Hit(1);
        });
        await pair.RunSeconds(8);
        await pair.Server.WaitAssertion(() =>
        {
            Hit(12);
            Assert.That(entities.GetComponent<MoodComponent>(human).CombatAdrenalineDamage,
                Is.EqualTo(FixedPoint2.New(13)));
        });
        await pair.RunSeconds(3);
        await pair.Server.WaitAssertion(() =>
        {
            var mood = entities.GetComponent<MoodComponent>(human);
            Hit(25, DamageableSystem.DamageOriginFlag.Chemical);
            Hit(FixedPoint2.FromCents(1299));
            Assert.That(mood.UncategorisedEffects.ContainsKey("DLCombatAdrenaline"), Is.False);
            Assert.That(mood.CombatAdrenalineDamage, Is.EqualTo(FixedPoint2.FromCents(2499)));
            Hit(FixedPoint2.FromCents(1));
            Assert.That(mood.UncategorisedEffects.ContainsKey("DLCombatAdrenaline"), Is.True);
            Assert.That(mood.CombatHits, Is.Empty);
            entities.EventBus.RaiseLocalEvent(human, new MoodRemoveEffectEvent("DLCombatAdrenaline"));
            Assert.That(mood.UncategorisedEffects.ContainsKey("DLCombatExhaustion"), Is.True);
            Hit(25);
            Assert.That(mood.UncategorisedEffects.ContainsKey("DLCombatAdrenaline"), Is.False);
            Assert.That(mood.CombatHits, Is.Empty);
        });
        await pair.CleanReturnAsync();
    }
}
