using System.Collections.Generic;
using System.Linq;
using Content.Server._DeepLagoon.Modsuits;
using Content.Server.Cargo.Systems;
using Content.Server.Materials;
using Content.Server.Power.Components;
using Content.Server.Storage.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Materials;
using Content.Shared.Stacks;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ModModuleRecyclingTests
{
    [Test]
    public async Task LooseModulesYieldOneSheetAndBuiltInsStayIntact()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
        var inputs = new List<(EntityUid Machine, EntityUid Item, string Id, bool Removable)>();
        var steel = 0;
        var plasteel = 0;
        await pair.Server.WaitAssertion(() =>
        {
            foreach (var proto in prototypes.EnumeratePrototypes<EntityPrototype>())
            {
                if (proto.Abstract || !proto.TryComp<ModModuleComponent>(out var module, em.ComponentFactory))
                    continue;

                var machine = em.SpawnAttachedTo("MaterialReclaimer", map.GridCoords);
                em.GetComponent<ApcPowerReceiverComponent>(machine).NeedsPower = false;
                em.GetComponent<MaterialReclaimerMagnetPickupComponent>(machine).MagnetEnabled = false;
                inputs.Add((machine, em.SpawnAttachedTo(proto.ID, map.GridCoords), proto.ID, module.Removable));
            }
        });
        await pair.RunSeconds(1);
        await pair.Server.WaitAssertion(() =>
        {
            var reclaimer = em.System<MaterialReclaimerSystem>();
            foreach (var (machine, item, id, removable) in inputs)
            {
                Assert.That(reclaimer.TryStartProcessItem(machine, item, predictSound: false), Is.EqualTo(removable), id);
                Assert.That(em.HasComponent<ActiveMaterialReclaimerComponent>(machine), Is.EqualTo(removable), id);
                if (!removable)
                    continue;

                Assert.That(reclaimer.TryStartProcessItem(machine, item, predictSound: false), Is.False, id);
                var composition = em.GetComponent<PhysicalCompositionComponent>(item).MaterialComposition;
                Assert.That(composition.Count, Is.EqualTo(1), id);
                var material = id is "ModModuleEnergyShield" or "ModModuleCloak" or "ModModuleBallisticArmor"
                    or "ModModuleFireArmor" or "ModModuleMeleeArmor" or "ModModuleLaserArmor" ? "Plasteel" : "Steel";
                Assert.That(composition[material], Is.EqualTo(100), id);
                if (material == "Steel")
                    steel++;
                else
                    plasteel++;
            }
        });
        await pair.RunSeconds(3);
        await pair.Server.WaitAssertion(() =>
        {
            foreach (var (machine, item, id, removable) in inputs)
            {
                Assert.That(em.EntityExists(item), Is.EqualTo(!removable), id);
                Assert.That(em.GetComponent<MaterialReclaimerComponent>(machine).ItemsProcessed, Is.EqualTo(removable ? 1 : 0), id);
                Assert.That(em.HasComponent<ActiveMaterialReclaimerComponent>(machine), Is.False, id);
            }

            var counts = new Dictionary<string, int>();
            var query = em.EntityQueryEnumerator<StackComponent, MetaDataComponent, TransformComponent>();
            while (query.MoveNext(out var uid, out var stack, out var meta, out var xform))
            {
                if (xform.MapID != map.MapId || (meta.Flags & MetaDataFlags.InContainer) != 0 || em.IsQueuedForDeletion(uid))
                    continue;
                var id = meta.EntityPrototype!.ID;
                counts[id] = counts.GetValueOrDefault(id) + stack.Count;
            }
            Assert.That(counts.Count, Is.EqualTo(2));
            int Sheets(ProtoId<MaterialPrototype> id) => counts[prototypes.Index(id).StackEntity!.Value.Id];
            Assert.That(Sheets("Steel"), Is.EqualTo(steel));
            Assert.That(Sheets("Plasteel"), Is.EqualTo(plasteel));
            TestContext.Out.WriteLine($"Steel {steel}, plasteel {plasteel}, built-in {inputs.Count - steel - plasteel}");
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RejectedModulesLeaveMachineReadyForHandAndMagnetInput()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid machine = default, noSlip = default, shield = default;
        await pair.Server.WaitAssertion(() =>
        {
            machine = em.SpawnAttachedTo("MaterialReclaimer", map.GridCoords);
            em.GetComponent<ApcPowerReceiverComponent>(machine).NeedsPower = false;
            em.GetComponent<MaterialReclaimerMagnetPickupComponent>(machine).MagnetEnabled = false;
        });
        await pair.RunSeconds(1);
        await pair.Server.WaitAssertion(() =>
        {
            var reclaimer = em.System<MaterialReclaimerSystem>();
            var user = em.SpawnAttachedTo("MobHuman", map.GridCoords);
            var suit = em.SpawnAttachedTo("ClothingModsuitStandartPowerCell", map.GridCoords);
            var modules = em.GetComponent<ModControlComponent>(suit).Modules;
            var storage = modules.ContainedEntities.Single(uid => em.GetComponent<ModModuleComponent>(uid).Family == "storage");
            var pocket = em.GetComponent<StorageComponent>(storage).Container;
            var cargo = em.SpawnAttachedTo("Crowbar", map.GridCoords);
            var containers = em.System<SharedContainerSystem>();
            Assert.That(reclaimer.TryStartProcessItem(machine, suit, predictSound: false), Is.False);
            Assert.That(reclaimer.TryStartProcessItem(machine, storage, predictSound: false), Is.False);
            Assert.That(modules.ContainedEntities, Does.Contain(storage));

            // Reconstruct a detached, occupied compartment from an old save.
            Assert.That(containers.Insert(cargo, pocket), Is.True);
            Assert.That(containers.Remove(storage, modules), Is.True);
            Assert.That(em.GetComponent<ModModuleComponent>(storage).Host, Is.Null);
            Assert.That(reclaimer.TryStartProcessItem(machine, storage, predictSound: false), Is.False);
            Assert.That(pocket.ContainedEntities, Does.Contain(cargo));
            Assert.That(em.HasComponent<ActiveMaterialReclaimerComponent>(machine), Is.False);

            var control = em.SpawnAttachedTo("ModModuleNoSlip", map.GridCoords);
            em.RemoveComponent<PhysicalCompositionComponent>(control);
            Assert.That(reclaimer.TryStartProcessItem(machine, control, predictSound: false), Is.False);
            noSlip = em.SpawnAttachedTo("ModModuleNoSlip", map.GridCoords);
            var pricing = em.System<PricingSystem>();
            Assert.That(pricing.GetPrice(noSlip), Is.EqualTo(pricing.GetPrice(control)));
            Assert.That(em.System<SharedHandsSystem>().TryPickupAnyHand(user, noSlip), Is.True);
            em.System<SharedInteractionSystem>().InteractUsing(user, noSlip, machine, map.GridCoords);
            Assert.That(em.GetComponent<ActiveMaterialReclaimerComponent>(machine).ReclaimingContainer.ContainedEntities,
                Does.Contain(noSlip));
            em.DeleteEntity(storage);
            em.DeleteEntity(suit);
            em.DeleteEntity(user);
        });
        await pair.RunSeconds(3);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.EntityExists(noSlip), Is.False);
            shield = em.SpawnAttachedTo("ModModuleEnergyShield", map.GridCoords);
            var magnet = em.GetComponent<MaterialReclaimerMagnetPickupComponent>(machine);
            magnet.MagnetEnabled = true;
            magnet.NextScan = pair.Server.ResolveDependency<IGameTiming>().CurTime;
            em.System<MaterialReclaimerMagnetPickupSystem>().Update(0);
            Assert.That(em.GetComponent<ActiveMaterialReclaimerComponent>(machine).ReclaimingContainer.ContainedEntities,
                Does.Contain(shield));
            magnet.MagnetEnabled = false;
        });
        await pair.RunSeconds(3);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.EntityExists(shield), Is.False);
            Assert.That(em.GetComponent<MaterialReclaimerComponent>(machine).ItemsProcessed, Is.EqualTo(2));
        });
        await pair.CleanReturnAsync();
    }
}
