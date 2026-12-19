using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Tests.Interaction;
using Content.Shared.Holopad;
using Content.Shared.Telephone;
using Robust.Client.GameObjects;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests.Sprite;

[TestFixture, NonParallelizable]
public sealed class HolopadVisualTest : InteractionTest
{
    [Test]
    public async Task RepeatedCallsKeepHologramPassAndMaskLayers()
    {
        var first = SEntMan.GetCoordinates(TargetCoords);
        var second = new EntityCoordinates(MapData.Grid, new Vector2(0.5f, 1.5f));
        await SetTile(Floor, SEntMan.GetNetCoordinates(second), grid: MapData.Grid);
        var a = await SpawnEntity("Holopad", first);
        var b = await SpawnEntity("Holopad", second);
        var caller = await SpawnEntity("MobHuman", first);
        var receiver = await SpawnEntity("MobVulpkanin", second);
        await SpawnEntity("APCBasic", first);
        await SpawnEntity("APCBasic", second);
        await RunTicks(25);

        for (var call = 0; call < 2; call++)
        {
            await Server.WaitAssertion(() =>
            {
                var start = new HolopadStartNewCallMessage(SEntMan.GetNetEntity(b)) { Actor = caller };
                SEntMan.EventBus.RaiseLocalEvent(a, start);
                Assert.That(SEntMan.GetComponent<TelephoneComponent>(b).CurrentState, Is.EqualTo(TelephoneState.Ringing));
                SEntMan.EventBus.RaiseLocalEvent(b, new HolopadAnswerCallMessage { Actor = receiver });
            });
            await RunTicks(12);

            foreach (var (pad, user) in new[] { (a, receiver), (b, caller) })
            {
                var projection = SEntMan.GetComponent<HolopadComponent>(pad).Hologram!.Value.Owner;
                var net = SEntMan.GetNetEntity(projection);
                var other = SEntMan.GetNetEntity(user);
                await Client.WaitAssertion(() => CheckProjection(CEntMan.GetEntity(net), CEntMan.GetEntity(other), user == receiver));
            }

            await Server.WaitPost(() => SEntMan.System<Content.Server.Telephone.TelephoneSystem>()
                .TerminateTelephoneCalls((a, SEntMan.GetComponent<TelephoneComponent>(a))));
            await RunSeconds(3);
            await Client.WaitAssertion(() => Assert.That(CEntMan.EntityQuery<HolopadHologramComponent>(), Is.Empty));
        }
    }

    private void CheckProjection(EntityUid uid, EntityUid target, bool hasStencil)
    {
        var component = CEntMan.GetComponent<HolopadHologramComponent>(uid);
        Assert.That(component.LinkedEntity, Is.EqualTo(target));
        var source = CEntMan.GetComponent<SpriteComponent>(target);
        var sprite = CEntMan.GetComponent<SpriteComponent>(uid);
        Assert.That(sprite.LayerData.Count, Is.EqualTo(source.LayerData.Count));
        Assert.That(CEntMan.System<SpriteSystem>().GetPostShaders(sprite), Has.Count.EqualTo(1));
        Assert.That(sprite.Offset, Is.EqualTo(component.Offset));
        Assert.That(sprite.LayerData.Select(layer => layer.State),
            Is.EqualTo(source.LayerData.Select(layer => layer.State)));

        if (!hasStencil)
            return;

        foreach (var shader in new[] { "StencilClear", "StencilMask" })
        {
            var index = source.LayerData.TakeWhile(layer => layer.ShaderPrototype?.Id != shader).Count();
            Assert.That(index, Is.LessThan(source.LayerData.Count), shader);
            Assert.That(sprite.LayerData[index].ShaderPrototype?.Id, Is.EqualTo(shader),
                "Stencil helpers must not render as ordinary body parts.");
        }
    }
}
