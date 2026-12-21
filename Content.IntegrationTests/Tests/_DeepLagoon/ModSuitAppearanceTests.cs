using System.Linq;
using Content.Client.Actions;
using Content.Client.Inventory;
using Content.Server._DeepLagoon.Modsuits;
using Content.Shared.Actions;
using Content.Shared.Clothing.Components;
using Content.Shared.Damage.Systems;
using Content.Shared.Humanoid;
using Content.Shared.Inventory;
using Robust.Client.GameObjects;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ModSuitAppearanceTests
{
    [Test]
    public async Task MagnateHairAndUniformFollowTheirOwnLocks()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server.EntMan;
        var client = pair.Client.EntMan;
        NetEntity wearer = default, uniform = default, quick = default, seal = default;
        const string hair = "HumanHairFloorlengthBedhead-floorlength_bedhead";
        await pair.Server.WaitAssertion(() =>
        {
            var user = server.SpawnAttachedTo("MobHuman", map.GridCoords);
            server.System<SharedGodmodeSystem>().EnableGodmode(user);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), user);
            server.System<SharedHumanoidAppearanceSystem>().AddMarking(user, "HumanHairFloorlengthBedhead", Color.Red, forced: true);
            var clothes = server.SpawnAttachedTo("ClothingUniformJumpskirtColorRed", map.GridCoords);
            var suit = server.SpawnAttachedTo("ClothingModsuitCaptainPowerCell", map.GridCoords);
            var inv = server.System<InventorySystem>();
            Assert.That(inv.TryEquip(user, clothes, "jumpsuit", force: true), Is.True);
            Assert.That(inv.TryEquip(user, suit, "back", force: true), Is.True);
            var control = server.GetComponent<ModControlComponent>(suit);
            wearer = server.GetNetEntity(user);
            uniform = server.GetNetEntity(clothes);
            quick = server.GetNetEntity(control.QuickEquipAction!.Value);
            seal = server.GetNetEntity(control.ActivateAction!.Value);
        });

        void Press(NetEntity button)
        {
            var id = client.GetEntity(button);
            client.System<ActionsSystem>().TriggerAction(id, client.GetComponent<InstantActionComponent>(id));
        }

        void Check(string phase, bool deployed, bool showHair, bool showUniform, bool chestOnly = false)
        {
            var uid = client.GetEntity(wearer);
            var inv = client.System<InventorySystem>();
            var sprite = client.GetComponent<SpriteComponent>(uid);
            var layers = client.GetComponent<InventorySlotsComponent>(uid).VisualLayerKeys;
            Assert.That(inv.TryGetSlotEntity(uid, "jumpsuit", out var item), Is.True, phase);
            Assert.That(item, Is.EqualTo(client.GetEntity(uniform)), phase);
            Assert.That(inv.TryGetSlotEntity(uid, "head", out var helmet), Is.EqualTo(deployed && !chestOnly), phase);
            if (deployed && !chestOnly && showHair)
                Assert.That(client.GetComponent<ClothingComponent>(helmet!.Value).HairOcclusion, Is.False,
                    "The open frame must not clip hair like a hat.");
            Assert.That(inv.TryGetSlotEntity(uid, "outerClothing", out _), Is.EqualTo(deployed), phase);
            Assert.That(client.System<SpriteSystem>().LayerMapTryGet((uid, sprite), hair, out var index, false), Is.True, phase);
            Assert.Multiple(() =>
            {
                Assert.That(sprite.LayerData[index].Visible, Is.EqualTo(showHair), phase + " hair");
                Assert.That(layers["jumpsuit"].Count > 0, Is.EqualTo(showUniform), phase + " uniform");
            });
        }

        await pair.RunTicksSync(15);
        await pair.Client.WaitAssertion(() => { Check("stowed", false, true, true); Press(quick); });
        await pair.RunSeconds(0.23f);
        await pair.Client.WaitAssertion(() => Check("waiting", false, true, true));
        await pair.RunSeconds(0.68f);
        await pair.Client.WaitAssertion(() => Check("chest first", true, true, false, chestOnly: true));
        await pair.RunSeconds(0.68f);
        await pair.Client.WaitAssertion(() => Check("visor second", true, false, false));
        await pair.RunSeconds(1.46f);
        await pair.Client.WaitAssertion(() => { Check("sealed", true, false, false); Press(seal); });
        await pair.RunSeconds(ModSuitControlTests.FullCycleWait);
        await pair.Client.WaitAssertion(() => { Check("reopened", true, true, true); Press(quick); });
        await pair.RunSeconds(1.55f);
        await pair.Client.WaitAssertion(() => Check("helmet and chest remain", true, true, true));
        await pair.RunSeconds(0.68f);
        await pair.Client.WaitAssertion(() => Check("chest last", true, true, true, chestOnly: true));
        await pair.RunSeconds(0.82f);
        await pair.Client.WaitAssertion(() => Check("folded", false, true, true));
        await pair.CleanReturnAsync();
    }
}
