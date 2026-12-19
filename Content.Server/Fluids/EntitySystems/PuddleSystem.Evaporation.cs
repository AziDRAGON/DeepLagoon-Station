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
    // Ordinary water spills keep their phase. Only a large simultaneous wave is split.
    private readonly PuddleSchedule _evaporating = new(minimumBatch: 256);
    private readonly PuddleSchedule _drying = new(minimumBatch: 16);
    private readonly Dictionary<string, FixedPoint2> _residueAmounts = new();

    // Skip building reaction sets only when the ingredients rule out every non-mixer recipe.
    private readonly HashSet<string> _singleReagentReactions = [];
    private readonly HashSet<(string, string)> _twoReagentReactions = [];

    private void CachePuddleReactions()
    {
        _singleReagentReactions.Clear();
        _twoReagentReactions.Clear();
        foreach (var reaction in _prototypeManager.EnumeratePrototypes<ReactionPrototype>())
        {
            if (reaction.MixingCategories != null)
                continue;

            var ingredients = reaction.Reactants.Keys;
            if (ingredients.Count == 1)
                _singleReagentReactions.Add(ingredients.First());
            else if (ingredients.Count == 2)
            {
                var first = ingredients.First();
                var second = ingredients.Last();
                _twoReagentReactions.Add((first, second));
                _twoReagentReactions.Add((second, first));
            }
        }
    }

    private void OnPrototypesReloaded(PrototypesReloadedEventArgs args)
    {
        if (args.WasModified<ReactionPrototype>())
            CachePuddleReactions();

        if (!args.ByType.TryGetValue(typeof(ReagentPrototype), out var reagents))
            return;

        // Only on a reagent reload. Even a spill with no active timer can become volatile.
        // Paused spills are refreshed on resume.
        var query = EntityQueryEnumerator<PuddleComponent>();
        while (query.MoveNext(out var uid, out var puddle))
        {
            if (puddle.Solution is not { } solution)
                continue;

            foreach (var (id, _) in solution.Comp.Solution.Contents)
            {
                if (!reagents.Modified.ContainsKey(id.Prototype))
                    continue;

                UpdateEvaporation((uid, puddle));
                break;
            }
        }
    }

    private void OnPuddleMapInit(Entity<PuddleComponent> puddle, ref MapInitEvent args)
    {
        // Maps can be initialized long after component startup.
        if (puddle.Comp.DryingDelay is { } delay)
            StartDryingTimer(puddle, delay);
    }

    private void OnPuddleStartup(Entity<PuddleComponent> puddle, ref ComponentStartup args)
    {
        if (puddle.Comp.DryingDelay is not { } delay)
        {
            // A saved puddle may have a deadline from a prototype that no longer dries.
            puddle.Comp.NextDrying = null;
            if (puddle.Comp.DryingStart != null)
            {
                puddle.Comp.DryingStart = null;
                Dirty(puddle);
            }

            UpdateEvaporation(puddle);
            return;
        }

        // Restored grids skip MapInit. Older saves have neither timer, or just the initial deadline.
        // A saved deadline can legitimately be zero at the start of a new server clock.
        if (puddle.Comp.DryingStart is not { } start)
        {
            // Leave both offsets unset on a pre-init map until MapInit.
            if (_map.IsInitialized(Transform(puddle).MapUid))
                StartDryingTimer(puddle, delay);

            return;
        }

        puddle.Comp.NextDrying ??= start;

        UpdateEvaporation(puddle);
    }

    private void StartDryingTimer(Entity<PuddleComponent> puddle, TimeSpan delay)
    {
        // MapInit may run while paused. Unpausing will shift both deadlines once.
        var start = PuddleTime(puddle) + delay;
        if (puddle.Comp.DryingStart == start)
            return;

        puddle.Comp.DryingStart = start;
        puddle.Comp.NextDrying = start;
        Dirty(puddle);
        UpdateEvaporation(puddle);
    }

    private void UpdateEvaporation(Entity<PuddleComponent> puddle)
    {
        if (!_solutionContainerSystem.ResolveSolution(puddle.Owner, puddle.Comp.SolutionName, ref puddle.Comp.Solution, out var solution))
            return;

        var (evaporates, residue, _) = GetPuddleProperties(solution);
        UpdateEvaporation(puddle, evaporates, residue);
    }

    // Each active puddle has one reusable node per applicable timer. No polling, including
    // when just one tile still contains water after a large spill.
    private sealed class PuddleSchedule(int minimumBatch)
    {
        private readonly SortedList<TimeSpan, LinkedList<EntityUid>> _buckets = [];
        private readonly Dictionary<EntityUid, (TimeSpan Due, LinkedListNode<EntityUid> Node)> _entries = [];

        private TimeSpan _batchUntil;
        private int _batchSize;

        public int BatchSize(TimeSpan due, int tickRate)
        {
            // Do not shrink the batch while a wave of simultaneous spills is disappearing.
            var size = Math.Max(minimumBatch, (_entries.Count + tickRate - 1) / tickRate);
            if (due >= _batchUntil || size > _batchSize)
            {
                _batchSize = size;
                _batchUntil = due + EvaporationCooldown;
            }

            return _batchSize;
        }

        public bool TryPeek(TimeSpan now, out EntityUid uid, out TimeSpan due)
        {
            due = default;
            if (_buckets.Count != 0 && _buckets.GetKeyAtIndex(0) <= now)
            {
                due = _buckets.GetKeyAtIndex(0);
                uid = _buckets.GetValueAtIndex(0).First!.Value;
                return true;
            }

            uid = default;
            return false;
        }

        public void Set(EntityUid uid, TimeSpan due)
        {
            if (_entries.TryGetValue(uid, out var entry))
            {
                if (entry.Due == due)
                    return;

                Detach(entry);
            }
            else
                entry.Node = new LinkedListNode<EntityUid>(uid);

            if (!_buckets.TryGetValue(due, out var bucket))
                _buckets.Add(due, bucket = new LinkedList<EntityUid>());

            bucket.AddLast(entry.Node);
            _entries[uid] = (due, entry.Node);
        }

        public void Remove(EntityUid uid)
        {
            if (_entries.Remove(uid, out var entry))
                Detach(entry);
        }

        private void Detach((TimeSpan Due, LinkedListNode<EntityUid> Node) entry)
        {
            var bucket = entry.Node.List!;
            bucket.Remove(entry.Node);
            if (bucket.Count == 0)
                _buckets.Remove(entry.Due);
        }
    }

    private void OnPuddlePaused(Entity<PuddleComponent> puddle, ref EntityPausedEvent args)
    {
        _drying.Remove(puddle);
        _evaporating.Remove(puddle);
    }

    private void OnPuddleUnpaused(Entity<PuddleComponent> puddle, ref EntityUnpausedEvent args)
    {
        if (TryComp<EvaporationComponent>(puddle, out var evaporation))
            evaporation.NextTick += args.PausedTime;

        if (puddle.Comp.DryingStart != null)
        {
            puddle.Comp.DryingStart += args.PausedTime;
            puddle.Comp.NextDrying += args.PausedTime;
            Dirty(puddle);
        }
        else if (puddle.Comp.DryingDelay is { } delay && LifeStage(puddle) == EntityLifeStage.MapInitialized)
        {
            // A legacy grid loaded on a paused staging map can skip MapInit.
            StartDryingTimer(puddle, delay);
            return;
        }

        // A paused grid can have been loaded, refilled or cleaned.
        UpdateEvaporation(puddle);
    }

    private void OnPuddleShutdown(Entity<PuddleComponent> puddle, ref ComponentShutdown args)
    {
        _drying.Remove(puddle);
        _evaporating.Remove(puddle);
    }

    private void TickEvaporation(PuddleSchedule schedule)
    {
        var now = _timing.CurTime;
        if (!schedule.TryPeek(now, out var uid, out var due))
            return;

        var remaining = schedule.BatchSize(due, _timing.TickRate);
        do
        {
            var puddle = _puddleQuery.GetComponent(uid);
            if (EntityManager.IsQueuedForDeletion(uid) ||
                !_solutionContainerSystem.ResolveSolution(uid, puddle.SolutionName, ref puddle.Solution, out var solution))
            {
                schedule.Remove(uid);
                continue;
            }

            // Keep the original deadline plus whole ticks spent waiting for this batch.
            // At 30 Hz a second exceeds 30 ticks by 1 µs. Discarding the fractional
            // lateness prevents a delayed batch from slipping another tick every second.
            var phase = now - TimeSpan.FromTicks((now - due).Ticks % _timing.TickPeriod.Ticks);
            var next = phase + EvaporationCooldown;
            var before = solution.Volume;
            bool remains;
            if (schedule == _evaporating)
            {
                var evaporation = Comp<EvaporationComponent>(uid);
                Evaporate(solution, evaporation.EvaporationAmount * EvaporationCooldown.TotalSeconds);
                evaporation.NextTick = next;
                remains = solution.Volume > FixedPoint2.Zero;
            }
            else
            {
                remains = DryResidue(solution);
                // Even if only water remains, a refill must wait until the next dose.
                puddle.NextDrying = next;
            }

            // Set the deadline before chemical events can change or refill the solution.
            if (remains)
                schedule.Set(uid, next);
            else
                schedule.Remove(uid);

            if (solution.Volume != before)
                FinishEvaporation(uid, puddle, solution);
        } while (--remaining > 0 && schedule.TryPeek(now, out uid, out due));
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

        // Group before mutating the solution. Only prototype IDs and amounts are needed
        // and no chemical events are raised until this pass has finished.
        _residueAmounts.Clear();
        foreach (var (id, amount) in solution.Contents)
            _residueAmounts[id.Prototype] = _residueAmounts.GetValueOrDefault(id.Prototype) + amount;

        var remains = false;
        foreach (var (prototype, quantity) in _residueAmounts)
        {
            if (_prototypeManager.Index<ReagentPrototype>(prototype).EvaporationSpeed > FixedPoint2.Zero)
                continue;

            remains |= quantity > ResiduePerSecond;
            if (quantity == solution.Volume)
            {
                // All remaining samples are variants of this prototype.
                solution.RemoveSolution(ResiduePerSecond);
                break;
            }

            var dose = FixedPoint2.Min(quantity, ResiduePerSecond);
            var missing = dose - solution.RemoveReagent(prototype, dose, ignoreReagentData: true);

            // The proportional split rounds each DNA/colour variant down. Distribute the
            // remaining hundredths across those variants, keeping their reagent data.
            for (var i = solution.Contents.Count - 1; missing > FixedPoint2.Zero && i >= 0; i--)
            {
                var id = solution.Contents[i].Reagent;
                if (id.Prototype == prototype)
                    missing -= solution.RemoveReagent(id, FixedPoint2.FromCents(1));
            }
        }

        return remains;
    }

    private void OnEvaporationMapInit(Entity<EvaporationComponent> entity, ref MapInitEvent args)
    {
        if (entity.Comp.NextTick == null || !HasComp<PuddleComponent>(entity))
            return;

        entity.Comp.NextTick = PuddleTime(entity) + EvaporationCooldown;
        if (!IsPaused(entity))
            _evaporating.Set(entity, entity.Comp.NextTick.Value);
    }

    private void OnEvaporationShutdown(Entity<EvaporationComponent> entity, ref ComponentShutdown args)
    {
        _evaporating.Remove(entity);
    }

    private (bool Evaporates, bool Residue, float Viscosity) GetPuddleProperties(Solution solution)
    {
        // Reuse the viscosity scan to decide which timers are still needed.
        var evaporates = false;
        var residue = false;
        var viscosity = 0f;
        foreach (var (reagent, _) in solution.Contents)
        {
            var prototype = _prototypeManager.Index<ReagentPrototype>(reagent.Prototype);
            viscosity = Math.Max(viscosity, prototype.Viscosity);
            if (prototype.EvaporationSpeed > FixedPoint2.Zero)
                evaporates = true;
            else
                residue = true;
        }

        return (evaporates, residue, viscosity);
    }

    private void UpdateEvaporation(Entity<PuddleComponent> puddle, bool evaporates, bool residue)
    {
        if (evaporates)
        {
            var evaporation = EnsureComp<EvaporationComponent>(puddle);
            // Preserve a running interval through a refill, even after an empty update in this tick.
            evaporation.NextTick ??= PuddleTime(puddle) + EvaporationCooldown;
            if (!IsPaused(puddle))
                _evaporating.Set(puddle, evaporation.NextTick.Value);
        }
        else if (TryComp<EvaporationComponent>(puddle, out var inactive))
        {
            // An inactive custom rate belongs to the puddle and must survive the next refill.
            if (inactive.EvaporationAmount == FixedPoint2.New(1))
                RemComp<EvaporationComponent>(puddle);
            else
            {
                inactive.NextTick = null;
                _evaporating.Remove(puddle);
            }
        }

        if (residue && puddle.Comp.DryingDelay != null && puddle.Comp.NextDrying is { } due && !IsPaused(puddle))
            _drying.Set(puddle, due);
        else
            _drying.Remove(puddle);
    }

    private void Evaporate(Solution solution, FixedPoint2 amount)
    {
        var contents = solution.Contents;
        // A single liquid or two distinct reagents need no grouping, temporary solution or re-mixing.
        if (contents.Count == 1 || contents.Count == 2 && contents[0].Reagent.Prototype != contents[1].Reagent.Prototype)
        {
            for (var i = contents.Count - 1; i >= 0; i--)
            {
                var id = contents[i].Reagent;
                var speed = _prototypeManager.Index<ReagentPrototype>(id.Prototype).EvaporationSpeed;
                if (speed <= FixedPoint2.Zero)
                    continue;

                if (contents.Count == 1)
                    solution.RemoveSolution(amount * speed);
                else
                    solution.RemoveReagent(id, amount * speed, ignoreReagentData: true);
            }
            return;
        }

        foreach (var (reagent, speed) in GetEvaporationSpeeds(solution))
            solution.SplitSolutionWithOnly(amount * speed, reagent);
    }

    private void FinishEvaporation(EntityUid uid, PuddleComponent puddle, Solution solution)
    {
        if (solution.Volume == FixedPoint2.Zero)
        {
            SpawnAttachedTo("PuddleSparkle", Transform(uid).Coordinates);
            QueueDel(uid);
        }

        _solutionContainerSystem.UpdateChemicals(puddle.Solution!.Value, needsReactionsProcessing: CanReact(solution));
    }

    private bool CanReact(Solution solution)
    {
        var contents = solution.Contents;
        if (contents.Count == 0)
            return false;
        if (contents.Count > 2)
            return true;

        var first = contents[0].Reagent.Prototype;
        if (_singleReagentReactions.Contains(first))
            return true;
        if (contents.Count == 1)
            return false;

        var second = contents[1].Reagent.Prototype;
        return _singleReagentReactions.Contains(second) || _twoReagentReactions.Contains((first, second));
    }
}
