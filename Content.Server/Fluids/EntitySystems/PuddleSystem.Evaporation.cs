using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.FixedPoint;
using Content.Shared.Fluids.Components;

namespace Content.Server.Fluids.EntitySystems;

public sealed partial class PuddleSystem
{
    private static readonly TimeSpan EvaporationCooldown = TimeSpan.FromSeconds(1);

    // DeepLagoon (AGPLv3). Refilling a spill must keep the original deadline.
    private static readonly FixedPoint2 ResiduePerSecond = FixedPoint2.New(0.3);
    private TimeSpan _nextResidueCheck;

    private void OnPuddleMapInit(Entity<PuddleComponent> puddle, ref MapInitEvent args)
    {
        if (puddle.Comp.DryingDelay is not { } delay)
            return;

        puddle.Comp.DryingStart = _timing.CurTime + delay;
        Dirty(puddle);
    }

    private void OnEvaporationMapInit(Entity<EvaporationComponent> entity, ref MapInitEvent args)
    {
        entity.Comp.NextTick = _timing.CurTime + EvaporationCooldown;
    }

    private void UpdateEvaporation(EntityUid uid, Solution solution)
    {
        if (HasComp<EvaporationComponent>(uid))
        {
            return;
        }

        if (solution.GetTotalPrototypeQuantity(GetEvaporatingReagents(solution)) > FixedPoint2.Zero)
        {
            var evaporation = AddComp<EvaporationComponent>(uid);
            evaporation.NextTick = _timing.CurTime + EvaporationCooldown;
            return;
        }

        RemComp<EvaporationComponent>(uid);
    }

    private void TickEvaporation()
    {
        // DeepLagoon (AGPLv3). Apply both losses before updating chemistry or removing the puddle.
        var curTime = _timing.CurTime;
        var checkResidue = curTime >= _nextResidueCheck;
        if (checkResidue)
            _nextResidueCheck = curTime + EvaporationCooldown;

        var evaporationQuery = GetEntityQuery<EvaporationComponent>();
        var xformQuery = GetEntityQuery<TransformComponent>();
        var query = EntityQueryEnumerator<PuddleComponent>();
        while (query.MoveNext(out var uid, out var puddle))
        {
            var dry = checkResidue && puddle.DryingDelay != null && curTime >= puddle.DryingStart;
            var evaporate = evaporationQuery.TryGetComponent(uid, out var evaporation) && evaporation.NextTick <= curTime;
            if (!dry && !evaporate)
                continue;

            if (!_solutionContainerSystem.ResolveSolution(uid, puddle.SolutionName, ref puddle.Solution, out var puddleSolution))
                continue;

            if (evaporate)
                evaporation!.NextTick += EvaporationCooldown;

            var previousVolume = puddleSolution.Volume;
            foreach (var (reagent, quantity) in puddleSolution.GetReagentPrototypes(_prototypeManager))
            {
                if (reagent.EvaporationSpeed > FixedPoint2.Zero)
                {
                    if (evaporate)
                    {
                        var amount = evaporation!.EvaporationAmount * EvaporationCooldown.TotalSeconds * reagent.EvaporationSpeed;
                        puddleSolution.SplitSolutionWithOnly(amount, reagent.ID);
                    }
                }
                else if (dry)
                {
                    puddleSolution.RemoveReagent(reagent.ID, FixedPoint2.Min(quantity, ResiduePerSecond), ignoreReagentData: true);
                }
            }

            if (previousVolume == puddleSolution.Volume)
                continue;

            // Despawn if we're done
            if (puddleSolution.Volume == FixedPoint2.Zero)
            {
                // Spawn a *sparkle*
                Spawn("PuddleSparkle", xformQuery.GetComponent(uid).Coordinates);
                QueueDel(uid);
            }

            _solutionContainerSystem.UpdateChemicals(puddle.Solution.Value);
        }
    }
}
