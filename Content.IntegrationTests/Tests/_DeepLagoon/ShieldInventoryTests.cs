using Content.IntegrationTests.Tests.Interaction;
using Content.Shared.Inventory;
using Content.Shared.Item.ItemToggle.Components;
using Content.Shared.Storage.EntitySystems;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ShieldInventoryTests : InteractionTest
{
    protected override string PlayerPrototype => "MobHuman";

    [TestCase("TelescopicShield")]
    [TestCase("EnergyShield")]
    [TestCase("EnergyShieldNfsd")]
    [TestCase("HardlightShield")]
    public async Task ShieldStaysFoldedInPocketAndBackpack(string prototype)
    {
        var shield = await SpawnTarget(prototype);
        var item = ToServer(shield);
        var toggle = SEntMan.GetComponent<ItemToggleComponent>(item);
        var coords = SEntMan.GetCoordinates(PlayerCoords);
        var bag = await SpawnEntity("ClothingBackpack", coords);
        var uniform = await SpawnEntity("ClothingUniformJumpsuitColorGrey", coords);
        var inventory = SEntMan.System<InventorySystem>();
        var storage = SEntMan.System<SharedStorageSystem>();
        await Server.WaitAssertion(() =>
        {
            Assert.That(inventory.TryEquip(SPlayer, uniform, "jumpsuit"), Is.True);
            Assert.That(inventory.TryEquip(SPlayer, bag, "back"), Is.True);
            Assert.That(inventory.TryEquip(SPlayer, item, "pocket1"), Is.True);
        });
        await CheckStored();

        await Server.WaitAssertion(() =>
        {
            Assert.That(inventory.TryUnequip(SPlayer, "pocket1", out _), Is.True);
            Assert.That(storage.Insert(bag, item, out _), Is.True);
            storage.OpenStorageUI(bag, SPlayer);
        });
        await CheckStored();

        await Pickup(shield);
        await CheckActivationAttempt(false);
        await UseInHand();
        Assert.That(toggle.Activated, Is.True);
        await RunSeconds(1);
        await UseInHand();
        Assert.That(toggle.Activated, Is.False);

        // Bypass reachability and interaction cooldown checks to exercise the storage guard itself.
        Task CheckActivationAttempt(bool blocked) => Server.WaitAssertion(() =>
        {
            var attempt = new ItemToggleActivateAttemptEvent(SPlayer);
            SEntMan.EventBus.RaiseLocalEvent(item, ref attempt);
            Assert.That(attempt.Cancelled, Is.EqualTo(blocked));
        });

        async Task CheckStored()
        {
            await CheckActivationAttempt(true);
            await Activate(shield);
            Assert.That(toggle.Activated, Is.False);
            await RunSeconds(1);
            await Activate(shield);
            Assert.That(toggle.Activated, Is.False);
            await RunSeconds(1);
        }
    }
}
