using Content.Server.Atmos.EntitySystems;
using Content.Shared.Atmos;
using Content.Shared.Botany;
using Content.Shared.Botany.Components;
using Content.Shared.Botany.Events;
using Content.Shared.Botany.Systems;

namespace Content.Server.Botany.Systems;

public sealed partial class PlantAtmosphericSystem : SharedPlantAtmosphericSystem
{
    public override void Initialize()
    {
        base.Initialize();
        _holderQuery = GetEntityQuery<PlantHolderComponent>();
        SubscribeLocalEvent<PlantAtmosphericComponent, PlantGrowEvent>(OnPlantGrow);
    }

    [Dependency] private AtmosphereSystem _atmosphere = default!;
    [Dependency] private PlantHolderSystem _plantHolder = default!;

     private EntityQuery<PlantHolderComponent> _holderQuery;

    private void OnPlantGrow(Entity<PlantAtmosphericComponent> ent, ref PlantGrowEvent args)
    {
        if (!_holderQuery.TryComp(ent.Owner, out var holder))
            return;

        var environment = _atmosphere.GetContainingMixture(ent.Owner, true, true) ?? GasMixture.SpaceGas;
        // Tolerances may mutate after this check, before the next scan.
        holder.LastHeatViolation = CheckRange(environment.Temperature,
            ent.Comp.LowHeatTolerance, ent.Comp.HighHeatTolerance);
        if (holder.LastHeatViolation.HasValue)
        {
            _plantHolder.AdjustsHealth((ent.Owner, holder), -ent.Comp.HeatToleranceDamage);
            holder.ImproperHeat = true;
        }
        else
            holder.ImproperHeat = false;

        holder.LastPressureViolation = CheckRange(environment.Pressure,
            ent.Comp.LowPressureTolerance, ent.Comp.HighPressureTolerance);
        if (holder.LastPressureViolation.HasValue)
        {
            _plantHolder.AdjustsHealth((ent.Owner, holder), -ent.Comp.PressureToleranceDamage);
            holder.ImproperPressure = true;
        }
        else
            holder.ImproperPressure = false;

        Dirty(ent);
    }

    private static AnalyzerViolation? CheckRange(float reading, float min, float max)
    {
        if (reading < min)
            return new AnalyzerViolation(reading, min);

        return reading > max ? new AnalyzerViolation(reading, max) : null;
    }
}
