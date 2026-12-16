using System.Linq;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.Reaction;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.FixedPoint;
using Content.Shared.Fluids.Components;
using Robust.Shared.Prototypes;

namespace Content.Server.Fluids.EntitySystems;

public sealed partial class PuddleSystem
{
    private static readonly TimeSpan EvaporationCooldown = TimeSpan.FromSeconds(1);

    // DeepLagoon (AGPLv3). Keep one removable deadline per spill, including across refills.
    private static readonly FixedPoint2 ResiduePerSecond = FixedPoint2.New(0.3);
    // Spills due on the same tick share a bucket. Reuse each node until the spill dries or is removed.
    private readonly SortedList<TimeSpan, LinkedList<EntityUid>> _drying = [];
    private readonly Dictionary<EntityUid, (TimeSpan Due, LinkedListNode<EntityUid> Node)> _deadlines = [];
    private int _scheduled;
    private TimeSpan _budgetUntil;
    private int _dryingBudget;

    // Pure spills cannot react with a missing ingredient or a mixer. Keep temperature-only reactions.
    private readonly HashSet<string> _singleReagentReactions = [];

    private void CacheSingleReagentReactions()
    {
        _singleReagentReactions.Clear();
        foreach (var reaction in _prototypeManager.EnumeratePrototypes<ReactionPrototype>())
        {
            if (reaction.MixingCategories == null && reaction.Reactants.Count == 1)
                _singleReagentReactions.Add(reaction.Reactants.Keys.First());
        }
    }

    private void OnReactionsReloaded(PrototypesReloadedEventArgs args)
    {
        if (args.WasModified<ReactionPrototype>())
            CacheSingleReagentReactions();
    }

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

    private void Schedule(TimeSpan due, LinkedListNode<EntityUid> node)
    {
        _deadlines[node.Value] = (due, node);
        if (IsPaused(node.Value))
            return;

        if (!_drying.TryGetValue(due, out var bucket))
            _drying.Add(due, bucket = new LinkedList<EntityUid>());

        bucket.AddLast(node);
        _scheduled++;
    }

    private void Unschedule(TimeSpan due, LinkedListNode<EntityUid> node)
    {
        if (node.List is not { } bucket)
            return;

        bucket.Remove(node);
        _scheduled--;
        if (bucket.Count == 0)
            _drying.Remove(due);
    }

    private void OnPuddlePaused(Entity<PuddleComponent> puddle, ref EntityPausedEvent args)
    {
        if (_deadlines.TryGetValue(puddle, out var entry))
            Unschedule(entry.Due, entry.Node);
    }

    private void OnPuddleUnpaused(Entity<PuddleComponent> puddle, ref EntityUnpausedEvent args)
    {
        if (puddle.Comp.DryingDelay == null)
            return;

        puddle.Comp.DryingStart += args.PausedTime;
        Dirty(puddle);
        if (_deadlines.TryGetValue(puddle, out var entry))
            Schedule(entry.Due + args.PausedTime, entry.Node);
    }

    private void OnPuddleShutdown(Entity<PuddleComponent> puddle, ref ComponentShutdown args)
    {
        if (_deadlines.Remove(puddle, out var entry))
            Unschedule(entry.Due, entry.Node);
    }

    private void TickResidue()
    {
        var now = _timing.CurTime;
        if (_drying.Count == 0 || _drying.GetKeyAtIndex(0) > now)
            return;

        // Keep the batch size stable for a full second even as finished spills disappear.
        var rate = _timing.TickRate;
        var batch = Math.Max(16, (_scheduled + rate - 1) / rate);
        if (now >= _budgetUntil || batch > _dryingBudget)
        {
            _dryingBudget = batch;
            _budgetUntil = now + EvaporationCooldown;
        }

        for (var i = 0; i < _dryingBudget && _drying.Count > 0; i++)
        {
            var due = _drying.GetKeyAtIndex(0);
            if (due > now)
                break;

            var node = _drying.GetValueAtIndex(0).First!;
            var uid = node.Value;
            Unschedule(due, node);
            var puddle = _puddleQuery.GetComponent(uid);
            if (EntityManager.IsQueuedForDeletion(uid) ||
                !_solutionContainerSystem.ResolveSolution(uid, puddle.SolutionName, ref puddle.Solution, out var solution))
            {
                _deadlines.Remove(uid);
                continue;
            }

            var before = solution.Volume;
            var remains = DryResidue(solution);
            if (remains)
            {
                // Anchor to the deadline so batching never adds a delay on each successive second.
                due += EvaporationCooldown;
                if (due <= now)
                    due = now + EvaporationCooldown;
                Schedule(due, node);
            }
            else
                _deadlines.Remove(uid);

            if (solution.Volume == before)
                continue;

            var contents = solution.Contents;
            var canReact = contents.Count > 1 ||
                           contents.Count == 1 && _singleReagentReactions.Contains(contents[0].Reagent.Prototype);
            FinishEvaporation(uid, puddle, solution, canReact);
        }
    }

    private bool DryResidue(Solution solution)
    {
        // A single reagent needs neither grouping by prototype nor a proportional split across variants.
        if (solution.Contents.Count == 1)
        {
            var id = solution.Contents[0].Reagent.Prototype;
            if (_prototypeManager.Index<ReagentPrototype>(id).EvaporationSpeed > FixedPoint2.Zero)
                return false;

            solution.RemoveSolution(ResiduePerSecond);
            return solution.Volume > FixedPoint2.Zero;
        }

        var remains = false;
        foreach (var (reagent, quantity) in solution.GetReagentPrototypes(_prototypeManager))
        {
            if (reagent.EvaporationSpeed > FixedPoint2.Zero)
                continue;

            remains |= quantity > ResiduePerSecond;
            solution.RemoveReagent(reagent.ID, FixedPoint2.Min(quantity, ResiduePerSecond), ignoreReagentData: true);
        }

        return remains;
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
        if (!residue || puddle.Comp.DryingDelay == null || due == default || _deadlines.ContainsKey(puddle))
            return;

        Schedule(due, new LinkedListNode<EntityUid>(puddle));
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

    private void FinishEvaporation(EntityUid uid, PuddleComponent puddle, Solution solution, bool canReact = true)
    {
        if (solution.Volume == FixedPoint2.Zero)
        {
            Spawn("PuddleSparkle", Transform(uid).Coordinates);
            QueueDel(uid);
        }

        _solutionContainerSystem.UpdateChemicals(puddle.Solution!.Value, needsReactionsProcessing: canReact);
    }
}
