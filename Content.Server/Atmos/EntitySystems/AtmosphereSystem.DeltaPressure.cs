using Content.Server.Atmos.Components;
using Content.Shared.Atmos;
using Content.Shared.Damage;
using Robust.Shared.Random;
using Robust.Shared.Threading;

namespace Content.Server.Atmos.EntitySystems;

public sealed partial class AtmosphereSystem
{
    /// <summary>
    /// The number of pairs of opposing directions we can have.
    /// This is Atmospherics.Directions / 2, since we always compare opposing directions
    /// (e.g. North vs South, East vs West, etc.).
    /// Used to determine the size of the opposing groups when processing delta pressure entities.
    /// </summary>
    private const int DeltaPressurePairCount = Atmospherics.Directions / 2;

    /// <summary>
    /// The length to pre-allocate list/dicts of delta pressure entities on a <see cref="GridAtmosphereComponent"/>.
    /// </summary>
    public const int DeltaPressurePreAllocateLength = 1000;

    private const int MinimumParallelDeltaPressureCount = 64;
    private DeltaPressureWork[] _deltaPressureWork = [];

    private struct DeltaPressureWork(int entityIndex, Vector2i position)
    {
        public readonly int EntityIndex = entityIndex;
        public readonly Vector2i Position = position;
        public (float Pressure, float Delta) Result;
    }

    private void ProcessDeltaPressureBatch(GridAtmosphereComponent atmosphere, int start, int count)
    {
        var entities = atmosphere.DeltaPressureEntities;
        var batchSize = Math.Max(1, DeltaPressureParallelBatchSize);
        var parallelThreshold = Math.Max(MinimumParallelDeltaPressureCount, 2L * batchSize);
        if (count <= parallelThreshold || _parallel.ParallelProcessCount <= 1)
        {
            for (var i = start; i < start + count; i++)
            {
                var entity = entities[i];
                if (!_random.Prob(entity.Comp.RandomDamageChance))
                    continue;

                var (pressure, delta) = CalculateDeltaPressure(atmosphere, entity.Comp.CurrentPosition);
                EnqueueDeltaPressureDamage(entity, atmosphere, pressure, delta);
            }
            return;
        }

        if (_deltaPressureWork.Length < count)
            Array.Resize(ref _deltaPressureWork, count);

        var selected = 0;
        for (var i = start; i < start + count; i++)
        {
            var component = entities[i].Comp;
            if (_random.Prob(component.RandomDamageChance))
                _deltaPressureWork[selected++] = new DeltaPressureWork(i, component.CurrentPosition);
        }

        // ProcessNow is a barrier. Tile data is read-only until it returns, and each worker writes one result slot.
        var job = new DeltaPressureParallelJob(atmosphere, _deltaPressureWork, batchSize);
        if (selected > parallelThreshold)
            _parallel.ProcessNow(job, selected);
        else
        {
            for (var i = 0; i < selected; i++)
                job.Execute(i);
        }

        for (var i = 0; i < selected; i++)
        {
            ref var work = ref _deltaPressureWork[i];
            EnqueueDeltaPressureDamage(entities[work.EntityIndex], atmosphere, work.Result.Pressure, work.Result.Delta);
        }
    }

    private static (float Pressure, float Delta) CalculateDeltaPressure(GridAtmosphereComponent gridAtmosComp, Vector2i position)
    {
        /*
         To make our comparisons a little bit faster, we take advantage of SIMD-accelerated methods
         in the NumericsHelpers class.

         This involves loading our values into a span in the form of opposing pairs,
         so simple vector operations like min/max/abs can be performed on them.
         */

        Span<float> pressures = stackalloc float[Atmospherics.Directions];

        GetBulkTileAtmospherePressures(
            gridAtmosComp,
            position,
            pressures);

        Span<float> opposingGroupA = stackalloc float[DeltaPressurePairCount];
        Span<float> opposingGroupB = stackalloc float[DeltaPressurePairCount];
        Span<float> opposingGroupMax = stackalloc float[DeltaPressurePairCount];

        // Directions are always in pairs: the number of directions is always even
        // (we must consider the future where Multi-Z is real)
        // Load values into opposing pairs.
        for (var i = 0; i < DeltaPressurePairCount; i++)
        {
            opposingGroupA[i] = pressures[i];
            opposingGroupB[i] = pressures[i + DeltaPressurePairCount];
        }

        // TODO ATMOS: Needs to be changed to batch operations so that more operations can actually be done in parallel.

        // Need to determine max pressure in opposing directions for absolute pressure calcs.
        NumericsHelpers.Max(opposingGroupA, opposingGroupB, opposingGroupMax);

        // Calculate pressure differences between opposing directions.
        NumericsHelpers.Sub(opposingGroupA, opposingGroupB);
        NumericsHelpers.Abs(opposingGroupA);

        var maxPressure = 0f;
        var maxDelta = 0f;
        for (var i = 0; i < DeltaPressurePairCount; i++)
        {
            maxPressure = MathF.Max(maxPressure, opposingGroupMax[i]);
            maxDelta = MathF.Max(maxDelta, opposingGroupA[i]);
        }

        return (maxPressure, maxDelta);
    }

    /// <summary>
    /// A DeltaPressure helper method that retrieves the pressures of all gas mixtures
    /// in the given array of <see cref="TileAtmosphere"/>s, and stores the results in the
    /// provided <paramref name="pressures"/> span.
    /// The tiles array length is limited to Atmosphereics.Directions.
    /// </summary>
    /// <param name="tiles">The tiles array to find the pressures of.</param>
    /// <param name="pressures">The span to store the pressures to - this should be the same length
    /// as the tile array.</param>
    /// <remarks>This is for internal use of the DeltaPressure system -
    /// it may not be a good idea to use this generically.</remarks>
    private static void GetBulkTileAtmospherePressures(
    GridAtmosphereComponent gridAtmosComp,
    Vector2i position,
    Span<float> pressures)
    {
#if DEBUG
        if (pressures.Length != Atmospherics.Directions)
            throw new ArgumentException(
                "Invalid pressure array length.");
#endif

        Span<float> mixtVol =
            stackalloc float[Atmospherics.Directions];

        Span<float> mixtTemp =
            stackalloc float[Atmospherics.Directions];

        Span<float> mixtMoles =
            stackalloc float[Atmospherics.Directions];

        Span<float> atmosR =
            stackalloc float[Atmospherics.Directions];

        for (var i = 0; i < Atmospherics.Directions; i++)
        {
            var direction = (AtmosDirection)(1 << i);
            var offset = position.Offset(direction);

            if (gridAtmosComp.Tiles.GetValueOrDefault(offset)
                is not { Air: { } mixture })
            {
                pressures[i] = 0f;
                mixtVol[i] = 1;
                mixtTemp[i] = 1;
                mixtMoles[i] = float.Epsilon;
                atmosR[i] = 1;
                continue;
            }

            mixtVol[i] = mixture.Volume;
            mixtTemp[i] = mixture.Temperature;
            mixtMoles[i] = mixture.TotalMoles;
            atmosR[i] = Atmospherics.R;
        }

        NumericsHelpers.Multiply(mixtMoles, atmosR);
        NumericsHelpers.Multiply(mixtMoles, mixtTemp);
        NumericsHelpers.Divide(mixtMoles, mixtVol, pressures);
    }

    /// <summary>
    /// Packs data into a <see cref="DeltaPressureDamageResult"/> data struct and enqueues it
    /// into the <see cref="GridAtmosphereComponent.DeltaPressureDamageResults"/> queue for
    /// later processing.
    /// </summary>
    /// <param name="ent">The entity to enqueue if necessary.</param>
    /// <param name="gridAtmosComp">The <see cref="GridAtmosphereComponent"/>
    /// containing the queue.</param>
    /// <param name="pressure">The current absolute pressure being experienced by the entity.</param>
    /// <param name="delta">The current delta pressure being experienced by the entity.</param>
    private static void EnqueueDeltaPressureDamage(Entity<DeltaPressureComponent> ent,
        GridAtmosphereComponent gridAtmosComp,
        float pressure,
        float delta)
    {
        var aboveMinPressure = pressure > ent.Comp.MinPressure;
        var aboveMinDeltaPressure = delta > ent.Comp.MinPressureDelta;
        if (!aboveMinPressure && !aboveMinDeltaPressure)
        {
            ent.Comp.IsTakingDamage = false;
            return;
        }

        gridAtmosComp.DeltaPressureDamageResults.Enqueue(new DeltaPressureDamageResult(ent,
            pressure,
            delta));
    }

    /// <summary>
    /// Calculates pressure without reading entity components or mutating the grid.
    /// </summary>
    /// <param name="atmosphere">The GridAtmosphereComponent to work with.</param>
    /// <param name="work">Prepared positions and per-index result slots.</param>
    /// <param name="cvarBatchSize">The batch size to use for this job.</param>
    private sealed class DeltaPressureParallelJob(
        GridAtmosphereComponent atmosphere,
        DeltaPressureWork[] work,
        int cvarBatchSize)
        : IParallelRobustJob
    {
        public int BatchSize => cvarBatchSize;

        public void Execute(int index)
        {
            ref var item = ref work[index];
            item.Result = CalculateDeltaPressure(atmosphere, item.Position);
        }
    }

    /// <summary>
    /// Struct that holds the result of delta pressure damage processing for an entity.
    /// This is only created and enqueued when the entity needs to take damage.
    /// </summary>
    /// <param name="Ent">The entity to deal damage to.</param>
    /// <param name="Pressure">The current absolute pressure the entity is experiencing.</param>
    /// <param name="DeltaPressure">The current delta pressure the entity is experiencing.</param>
    public readonly record struct DeltaPressureDamageResult(
        Entity<DeltaPressureComponent> Ent,
        float Pressure,
        float DeltaPressure);

    /// <summary>
    /// Does damage to an entity depending on the pressure experienced by it, based on the
    /// entity's <see cref="DeltaPressureComponent"/>.
    /// </summary>
    /// <param name="ent">The entity to apply damage to.</param>
    /// <param name="pressure">The absolute pressure being exerted on the entity.</param>
    /// <param name="deltaPressure">The delta pressure being exerted on the entity.</param>
    private void PerformDamage(Entity<DeltaPressureComponent> ent, float pressure, float deltaPressure)
    {
        var maxPressure = Math.Max(pressure - ent.Comp.MinPressure, deltaPressure - ent.Comp.MinPressureDelta);
        var appliedDamage = ScaleDamage(ent, ent.Comp.BaseDamage, maxPressure);

        _damage.TryChangeDamage(ent, appliedDamage, ignoreResistances: true, interruptsDoAfters: false);
        ent.Comp.IsTakingDamage = true;
    }

    /// <summary>
    /// Returns a new DamageSpecifier scaled based on values on an entity with a DeltaPressureComponent.
    /// </summary>
    /// <param name="ent">The entity to base the manipulations off of (pull scaling type)</param>
    /// <param name="damage">The base damage specifier to scale.</param>
    /// <param name="pressure">The pressure being exerted on the entity.</param>
    /// <returns>A scaled DamageSpecifier.</returns>
    private static DamageSpecifier ScaleDamage(Entity<DeltaPressureComponent> ent, DamageSpecifier damage, float pressure)
    {
        var factor = ent.Comp.ScalingType switch
        {
            DeltaPressureDamageScalingType.Threshold => 1f,
            DeltaPressureDamageScalingType.Linear => pressure * ent.Comp.ScalingPower,
            DeltaPressureDamageScalingType.Log =>
                (float) Math.Log(pressure, ent.Comp.ScalingPower),
            _ => throw new ArgumentOutOfRangeException(nameof(ent), "Invalid damage scaling type!"),
        };

        return damage * factor;
    }
}
