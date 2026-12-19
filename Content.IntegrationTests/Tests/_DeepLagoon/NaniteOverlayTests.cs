using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Content.Client._Mono.NaniteOverlay;
using Content.IntegrationTests.Tests.Interaction;
using Content.Shared._Mono.NaniteOverlay;
using Content.Shared.Damage;
using Content.Shared.FixedPoint;
using Robust.Client.GameObjects;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class NaniteOverlayTests : InteractionTest
{
    [Test]
    public async Task RepairClearsTintWhileHoldingApplicator()
    {
        var wall = await SpawnTarget("WallSolidDiagonal");
        var serverWall = STarget.Value;
        var clientWall = CTarget.Value;
        var tool = await PlaceInHands("NaniteApplicator", enableToggleable: false);
        var original = Color.LightGray;
        await Client.WaitPost(() => CEntMan.System<SpriteSystem>().SetColor(clientWall, original));

        Color Tint() => CEntMan.GetComponent<SpriteComponent>(clientWall).Color;

        void CheckDamageTint()
        {
            var color = Tint();
            Assert.That(color.R, Is.GreaterThan(0f));
            Assert.That(color.G, Is.Zero);
            Assert.That(color.B, Is.Zero);
        }

        async Task DamageWall()
        {
            await Server.WaitPost(() =>
            {
                var damage = new DamageSpecifier { DamageDict = { ["Blunt"] = 490 } };
                SEntMan.System<DamageableSystem>().TryChangeDamage(serverWall, damage,
                    ignoreResistances: true, ignoreGlobalModifiers: true);
            });
            await RunSeconds(1.6f);
            await Client.WaitAssertion(CheckDamageTint);
        }

        void CheckLateReply()
        {
            Assert.That(Tint(), Is.EqualTo(original));
            var reply = new NaniteOverlayMessage([wall], [500]);
            CEntMan.System<NaniteOverlaySystem>().OnNaniteOverlayMessage(reply, default);
            Assert.That(Tint(), Is.EqualTo(original));
        }

        async Task CheckFixtureAtEdge()
        {
            // Centre distance 5.25, but the diagonal wall extends inside the radius of 5.
            await Server.WaitPost(() => Transform.SetCoordinates(SPlayer,
                SEntMan.GetCoordinates(TargetCoords).Offset(new Vector2(-3.15f, -4.2f))));
            await RunSeconds(1.6f);
            await Client.WaitAssertion(() =>
            {
                var transform = CEntMan.System<SharedTransformSystem>();
                var distance = Vector2.Distance(transform.GetWorldPosition(CPlayer), transform.GetWorldPosition(clientWall));
                Assert.That(distance, Is.EqualTo(5.25f).Within(0.01f));
                CheckDamageTint();
            });
        }

        await DamageWall();
        await CheckFixtureAtEdge();
        await Server.WaitPost(() => Transform.SetCoordinates(SPlayer, SEntMan.GetCoordinates(PlayerCoords)));
        await RunTicks(8);
        await Interact();
        await RunSeconds(1.6f);
        await Server.WaitAssertion(() =>
        {
            Assert.That(Hands.ActiveHandEntity, Is.EqualTo(SEntMan.GetEntity(tool)));
            Assert.That(SEntMan.GetComponent<DamageableComponent>(serverWall).TotalDamage, Is.EqualTo(FixedPoint2.Zero));
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(CEntMan.GetComponent<DamageableComponent>(clientWall).TotalDamage, Is.EqualTo(FixedPoint2.Zero));
            Assert.That(CEntMan.HasComponent<NaniteOverlayEyeComponent>(CPlayer), Is.True);
            CheckLateReply();
        });

        await DamageWall();
        await Server.WaitPost(() => Transform.SetCoordinates(SPlayer,
            SEntMan.GetCoordinates(PlayerCoords).Offset(new Vector2(-6, 0))));
        await RunSeconds(1.6f);
        await Client.WaitAssertion(CheckLateReply);
        await CheckFixtureAtEdge();

        await Server.WaitPost(() => Transform.SetCoordinates(SPlayer, SEntMan.GetCoordinates(PlayerCoords)));
        await RunSeconds(1.6f);
        await Client.WaitAssertion(CheckDamageTint);
        await Drop();
        await RunTicks(8);
        await Client.WaitAssertion(() => Assert.That(Tint(), Is.EqualTo(original)));

        await Pickup(tool);
        await RunTicks(10);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var timer = typeof(NaniteOverlaySystem).GetField("_updateTimer", flags)!;
        var colors = typeof(NaniteOverlaySystem).GetField("_modifiedEntities", flags)!;
        Dictionary<EntityUid, Color> Tracked() =>
            (Dictionary<EntityUid, Color>) colors.GetValue(CEntMan.System<NaniteOverlaySystem>())!;

        await Client.WaitAssertion(() =>
        {
            CheckDamageTint();
            Assert.That(Tracked()[clientWall], Is.EqualTo(original));
            // Keep the periodic sweep out of the deletion and unequip sequence.
            timer.SetValue(CEntMan.System<NaniteOverlaySystem>(), 10f);
        });

        await Server.WaitPost(() => SEntMan.DeleteEntity(serverWall));
        await RunTicks(5);
        await Client.WaitAssertion(() =>
        {
            Assert.That(CEntMan.EntityExists(clientWall), Is.False);
            Assert.That(CEntMan.HasComponent<NaniteOverlayEyeComponent>(CPlayer), Is.True);
            Assert.That(Tracked()[clientWall], Is.EqualTo(original));
        });

        await Drop();
        await RunTicks(8);
        await Client.WaitAssertion(() =>
        {
            var overlay = CEntMan.System<NaniteOverlaySystem>();
            Assert.That(CEntMan.HasComponent<NaniteOverlayEyeComponent>(CPlayer), Is.False);
            Assert.That(timer.GetValue(overlay), Is.EqualTo(0f));
            Assert.That(Tracked(), Is.Empty);

            Assert.That(CTiming.IsFirstTimePredicted, Is.True);
            overlay.Update(0f);
            Assert.That(Tracked(), Is.Empty);
        });
    }
}
