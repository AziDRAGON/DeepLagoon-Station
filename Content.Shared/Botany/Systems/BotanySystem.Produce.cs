using Content.Shared.Botany.Components;
using Content.Shared.Botany.Items.Components;
using Content.Shared.EntityEffects;
using Content.Shared.Examine;
using Content.Shared.Random.Helpers;
using JetBrains.Annotations;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Random;

namespace Content.Shared.Botany.Systems;

public sealed partial class BotanySystem
{
    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<ProduceComponent, ExaminedEvent>(OnProduceExamined);
        SubscribeLocalEvent<SeedComponent, ExaminedEvent>(OnExamined);
        SubscribeLocalEvent<SeedComponent, ComponentShutdown>(OnSeedShutdown);
        SubscribeLocalEvent<ProduceComponent, ComponentShutdown>(OnProduceShutdown);
        SubscribeLocalEvent<BotanySwabComponent, ComponentShutdown>(OnSwabShutdown);
    }

    [Dependency] private SharedEntityEffectsSystem _entityEffects = default!;
    [Dependency] private INetManager _net = default!;

    private void OnProduceExamined(Entity<ProduceComponent> ent, ref ExaminedEvent args)
    {
        if (!TryGetPlantComponent<PlantComponent>(ent.Comp.PlantData, ent.Comp.PlantProtoId, out var plant))
            return;

        using (args.PushGroup(nameof(ProduceComponent)))
        {
            foreach (var m in plant.Mutations)
            {
                // Don't show mutations that have no effect on produce (sentience)
                if (!m.AppliesToProduce)
                    continue;

                if (m.Description != null)
                    args.PushMarkup(Loc.GetString(m.Description));
            }
        }
    }

    private void ProduceGrown(Entity<ProduceComponent> ent)
    {
        // Solution entities are created on the server and do not exist on predicted produce yet.
        if (_net.IsClient)
            return;

        if (!TryGetPlantComponent<PlantComponent>(ent.Comp.PlantData, ent.Comp.PlantProtoId, out var plant)
            || !TryGetPlantComponent<PlantChemicalsComponent>(ent.Comp.PlantData, ent.Comp.PlantProtoId, out var chems))
            return;

        foreach (var mutation in plant.Mutations)
        {
            if (mutation.AppliesToProduce)
                _entityEffects.TryApplyEffect(ent.Owner, mutation.Effect);
        }

        if (!_solutionContainer.EnsureSolution(ent.Owner, ent.Comp.TargetSolution, out var solution))
            return;
        solution.RemoveAllSolution();

        foreach (var (chem, quantity) in chems.Chemicals)
        {
            var amount = quantity.GetAmount(plant.Potency);
            solution.MaxVolume += amount;
            solution.AddReagent(chem, amount);
        }
    }

    /// <summary>
    /// Spawns a produce item from a plant and produces the produce.
    /// </summary>
    [PublicAPI]
    public void SpawnProduce(
        Entity<PlantComponent?, PlantDataComponent?> ent,
        EntityCoordinates position,
        int amount)
    {
        if (!Resolve(ent, ref ent.Comp1, ref ent.Comp2, false))
            return;

        var random = SharedRandomExtensions.PredictedRandom(_timing, GetNetEntity(ent));
        for (var i = 0; i < amount; i++)
        {
            var product = random.Pick(ent.Comp2.ProductPrototypes);
            var entity = PredictedSpawnAtPosition(product, position);
            _transform.SetLocalPosition(entity, Transform(entity).LocalPosition +
                new System.Numerics.Vector2(random.NextFloat(-0.25f, 0.25f), random.NextFloat(-0.25f, 0.25f)));

            var produce = EnsureComp<ProduceComponent>(entity);
            produce.PlantProtoId = MetaData(ent.Owner).EntityPrototype!.ID;
            produce.PlantData = ClonePlantSnapshotData(ent.Owner, parent: entity);
            Dirty(entity, produce);
            ProduceGrown((entity, produce));
            _appearance.SetData(entity, ProduceVisuals.Potency, ent.Comp1.Potency);
        }
    }
}
