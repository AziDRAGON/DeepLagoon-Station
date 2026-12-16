using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.FixedPoint;
using Content.Shared.Fluids.Components;

namespace Content.Server.Fluids.EntitySystems;

public sealed partial class PuddleSystem
{
    private static readonly TimeSpan EvaporationCooldown = TimeSpan.FromSeconds(1);

    // DeepLagoon (AGPLv3). Keep one removable deadline per spill, including across refills.
    private static readonly FixedPoint2 ResiduePerSecond = FixedPoint2.New(0.3);
    private readonly SortedSet<(TimeSpan Due, EntityUid Uid)> _drying = [];
    private readonly Dictionary<EntityUid, TimeSpan> _deadlines = [];
    private TimeSpan _budgetUntil;
    private int _dryingBudget;

    private void OnPuddleMapInit(Entity<PuddleComponent> puddle, ref MapInitEvent args)
    {
        if (puddle.Comp.DryingDelay is not { } delay)
            return;

        puddle.Comp.DryingStart = _timing.CurTime + delay;
        Dirty(puddle);
        UpdateEvaporation(puddle);
    }

    private void OnPuddleStartup(Entity<PuddleComponent> puddle, ref ComponentStartup args)
    {
        // Restored maps have already had MapInit.
        if (puddle.Comp.DryingStart != default)
            UpdateEvaporation(puddle);
    }

    private void UpdateEvaporation(Entity<PuddleComponent> puddle)
    {
        if (_solutionContainerSystem.ResolveSolution(puddle.Owner, puddle.Comp.SolutionName, ref puddle.Comp.Solution, out var solution))
            UpdateEvaporation(puddle, solution);
    }

    private void OnPuddlePaused(Entity<PuddleComponent> puddle, ref EntityPausedEvent args)
    {
        if (_deadlines.TryGetValue(puddle, out var due))
            _drying.Remove((due, puddle));
    }

    private void OnPuddleUnpaused(Entity<PuddleComponent> puddle, ref EntityUnpausedEvent args)
    {
        if (puddle.Comp.DryingDelay == null)
            return;

        puddle.Comp.DryingStart += args.PausedTime;
        Dirty(puddle);
        if (!_deadlines.TryGetValue(puddle, out var due))
            return;

        due += args.PausedTime;
        _deadlines[puddle] = due;
        _drying.Add((due, puddle));
    }

    private void OnPuddleShutdown(Entity<PuddleComponent> puddle, ref ComponentShutdown args)
    {
        if (_deadlines.Remove(puddle, out var due))
            _drying.Remove((due, puddle));
    }

    private void TickResidue()
    {
        var now = _timing.CurTime;
        if (_drying.Count == 0 || _drying.Min.Due > now)
            return;

        // Keep the batch size stable for a full second even as finished spills disappear.
        var rate = _timing.TickRate;
        var batch = Math.Max(16, (_drying.Count + rate - 1) / rate);
        if (now >= _budgetUntil || batch > _dryingBudget)
        {
            _dryingBudget = batch;
            _budgetUntil = now + EvaporationCooldown;
        }

        for (var i = 0; i < _dryingBudget && _drying.Count > 0; i++)
        {
            var next = _drying.Min;
            var (due, uid) = next;
            if (due > now)
                break;

            _drying.Remove(next);
            var puddle = _puddleQuery.GetComponent(uid);
            if (EntityManager.IsQueuedForDeletion(uid) ||
                !_solutionContainerSystem.ResolveSolution(uid, puddle.SolutionName, ref puddle.Solution, out var solution))
            {
                _deadlines.Remove(uid);
                continue;
            }

            var before = solution.Volume;
            var remains = false;
            foreach (var (reagent, quantity) in solution.GetReagentPrototypes(_prototypeManager))
            {
                if (reagent.EvaporationSpeed > FixedPoint2.Zero)
                    continue;

                remains |= quantity > ResiduePerSecond;
                solution.RemoveReagent(reagent.ID, FixedPoint2.Min(quantity, ResiduePerSecond), ignoreReagentData: true);
            }

            if (remains)
            {
                // Anchor to the deadline so batching never adds a delay on each successive second.
                due += EvaporationCooldown;
                if (due <= now)
                    due = now + EvaporationCooldown;
                _deadlines[uid] = due;
                _drying.Add((due, uid));
            }
            else
                _deadlines.Remove(uid);

            if (solution.Volume != before)
                FinishEvaporation(uid, puddle, solution);
        }
    }

    private void OnEvaporationMapInit(Entity<EvaporationComponent> entity, ref MapInitEvent args)
    {
        entity.Comp.NextTick = _timing.CurTime + EvaporationCooldown;
    }

    private void UpdateEvaporation(Entity<PuddleComponent> puddle, Solution solution)
    {
        // Inspect the contents once without allocating a list of evaporating reagents on each change.
        var evaporates = false;
        var residue = false;
        foreach (var (reagent, _) in solution.Contents)
        {
            if (_prototypeManager.Index<ReagentPrototype>(reagent.Prototype).EvaporationSpeed > FixedPoint2.Zero)
                evaporates = true;
            else
                residue = true;

            if (evaporates && residue)
                break;
        }

        if (evaporates && !HasComp<EvaporationComponent>(puddle))
        {
            var evaporation = AddComp<EvaporationComponent>(puddle);
            evaporation.NextTick = _timing.CurTime + EvaporationCooldown;
        }

        var due = puddle.Comp.DryingStart;
        if (!residue || puddle.Comp.DryingDelay == null || due == default || !_deadlines.TryAdd(puddle, due))
            return;

        if (!IsPaused(puddle))
            _drying.Add((due, puddle));
    }

    private void TickEvaporation()
    {
        var query = EntityQueryEnumerator<EvaporationComponent, PuddleComponent>();
        var curTime = _timing.CurTime;
        while (query.MoveNext(out var uid, out var evaporation, out var puddle))
        {
            if (evaporation.NextTick > curTime)
                continue;

            evaporation.NextTick += EvaporationCooldown;

            if (!_solutionContainerSystem.ResolveSolution(uid, puddle.SolutionName, ref puddle.Solution, out var puddleSolution))
                continue;

            var before = puddleSolution.Volume;
            foreach ((string evaporatingReagent, FixedPoint2 evaporatingSpeed) in GetEvaporationSpeeds(puddleSolution))
            {
                var reagentTick = evaporation.EvaporationAmount * EvaporationCooldown.TotalSeconds * evaporatingSpeed;
                puddleSolution.SplitSolutionWithOnly(reagentTick, evaporatingReagent);
            }

            if (puddleSolution.Volume != before)
                FinishEvaporation(uid, puddle, puddleSolution);
        }
    }

    private void FinishEvaporation(EntityUid uid, PuddleComponent puddle, Solution solution)
    {
        if (solution.Volume == FixedPoint2.Zero)
        {
            Spawn("PuddleSparkle", Transform(uid).Coordinates);
            QueueDel(uid);
        }

        _solutionContainerSystem.UpdateChemicals(puddle.Solution!.Value);
    }
}
