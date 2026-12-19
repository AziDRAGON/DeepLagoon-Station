using System.Linq;
using Content.IntegrationTests.Tests.Interaction;
using Content.Server.Silicons.Borgs;
using Content.Shared.Silicons.Borgs.Components;
using Content.Shared.Wieldable;
using Content.Shared.Wieldable.Components;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class BorgEnergySwordTests : InteractionTest
{
    [Test]
    public async Task SwordActivatesInBorgHandButNotInModule()
    {
        var coords = SEntMan.GetCoordinates(TargetCoords);
        var chassis = await SpawnEntity("BorgChassisSyndicateAssault", coords);
        var module = await SpawnEntity("BorgModuleEsword", coords);
        var borg = SEntMan.System<BorgSystem>();
        var wield = SEntMan.System<SharedWieldableSystem>();

        await Server.WaitAssertion(() =>
        {
            var modules = SEntMan.GetComponent<BorgChassisComponent>(chassis).ModuleContainer;
            Assert.That(SEntMan.System<SharedContainerSystem>().Insert(module, modules), Is.True);
            borg.InstallModule(chassis, module, null);
        });

        EntityUid? original = null;
        for (var i = 0; i < 2; i++)
        {
            if (i > 0)
                await RunSeconds(1.1f); // Let the sword's wield delay expire.

            await Server.WaitAssertion(() =>
            {
                borg.SelectModule(chassis, module);
                var items = SEntMan.GetComponent<ItemBorgModuleComponent>(module);
                var sword = items.ProvidedItems.Values.Single(uid =>
                    SEntMan.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "CyborgEnergySwordDouble");
                original ??= sword;
                Assert.That(sword, Is.EqualTo(original.Value));
                Assert.That(HandSys.IsHolding(chassis, sword, out var hand), Is.True);
                HandSys.TrySetActiveHand(chassis, hand!.Name);

                var weapon = SEntMan.GetComponent<WieldableComponent>(sword);
                Assert.That(wield.TryWield(sword, weapon, chassis), Is.True);
                Assert.That(ItemToggleSys.IsActivated(sword), Is.True);
                Assert.That(wield.TryUnwield(sword, weapon, chassis), Is.True);
                Assert.That(ItemToggleSys.IsActivated(sword), Is.False);

                borg.UnselectModule(chassis);
                Assert.That(SEntMan.System<SharedContainerSystem>().TryGetContainingContainer(sword, out var stored), Is.True);
                Assert.That(stored, Is.SameAs(items.ProvidedContainer));
                Assert.That(ItemToggleSys.TryActivate(sword, chassis), Is.False);
                Assert.That(ItemToggleSys.IsActivated(sword), Is.False);
            });
        }
    }
}
