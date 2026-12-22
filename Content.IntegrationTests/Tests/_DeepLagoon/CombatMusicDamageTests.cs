using System.Linq;
using System.Numerics;
using Content.Shared.Audio.Events;
using Content.Shared.CombatMode;
using Content.Shared.Damage;
using Content.Shared.Damage.Prototypes;
using Content.Shared.Hands.EntitySystems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class CombatMusicDamageTests
{
    private static readonly ProtoId<DamageTypePrototype> Blunt = "Blunt";

    private sealed class Recorder : EntitySystem
    {
        public int CueCount;
        public NetEntity Body;
        public override void Initialize()
        {
            base.Initialize();
            SubscribeNetworkEvent<CombatMusicHitEvent>(ev => { CueCount++; Body = ev.Body; });
        }
    }

    [Test]
    public async Task OnlyActualCombatReachesTheParticipant()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        EntityUid player = default, other = default, bystander = default;
        NetEntity me = default;
        await pair.Server.WaitPost(() =>
        {
            var em = pair.Server.EntMan;
            var at = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
            player = em.SpawnAtPosition("MobHuman", at);
            other = em.SpawnAtPosition("MobHuman", at);
            bystander = em.SpawnAtPosition("MobHuman", at);
            me = em.GetNetEntity(player);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), player);
        });
        await pair.RunTicksSync(16);

        async Task Check(int expected)
        {
            await pair.RunTicksSync(20);
            await pair.Client.WaitAssertion(() =>
            {
                var received = pair.Client.EntMan.System<Recorder>();
                Assert.That(received.CueCount, Is.EqualTo(expected));
                if (expected > 0)
                    Assert.That(received.Body, Is.EqualTo(me));
            });
        }

        void Hit(EntityUid target, EntityUid? source, int amount = 1)
        {
            var type = pair.Server.ResolveDependency<IPrototypeManager>().Index(Blunt);
            var result = pair.Server.EntMan.System<DamageableSystem>().TryChangeDamage(target,
                new DamageSpecifier(type, amount), ignoreResistances: true, origin: source);
            if (amount > 0)
                Assert.That(result?.GetTotal().Float(), Is.GreaterThan(0));
        }

        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.EntMan.System<SharedCombatModeSystem>().SetInCombatMode(player, true);
            Hit(player, null);
            Hit(player, player);
            Hit(other, bystander);
            var crate = pair.Server.EntMan.SpawnAtPosition("CrateGenericSteel", map.GridCoords);
            Hit(crate, player, 10);
            Hit(player, other, -1);
        });
        await Check(0);
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.EntMan.System<SharedCombatModeSystem>().SetInCombatMode(player, false);
            Hit(player, other);
        });
        await Check(1);
        await pair.Server.WaitAssertion(() =>
        {
            for (var i = 0; i < 10; i++)
                Hit(other, player);
        });
        await Check(2);
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var gun = em.SpawnAtPosition("WeaponLaserCarbine", new EntityCoordinates(map.Grid, new Vector2(.5f, .5f)));
            Assert.That(em.System<SharedHandsSystem>().TryPickupAnyHand(player, gun), Is.True);
            Hit(other, gun);
        });
        await Check(3);
        await pair.CleanReturnAsync();
    }
}
