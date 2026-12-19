using System.Linq;
using Content.Shared.Botany.Components;
using Content.Shared.Botany.Events;
using Content.Shared.Botany.Items.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.DoAfter;
using Content.Shared.Interaction;
using Content.Shared.Interaction.Events;
using Content.Shared.Item.ItemToggle;
using Content.Shared.Item.ItemToggle.Components;
using Content.Shared.Popups;
using JetBrains.Annotations;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Network;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Shared.Botany.Systems;

/// <summary>
/// Handles plant analyzer scans and their user interface state.
/// </summary>
public sealed partial class PlantAnalyzerSystem : EntitySystem
{
    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<PlantAnalyzerComponent, ComponentShutdown>(OnShutdown);
        SubscribeLocalEvent<PlantSpeciesChangedEvent>(OnSpeciesChanged);
        SubscribeLocalEvent<PlantAnalyzerComponent, AfterInteractEvent>(OnAfterInteract);
        SubscribeLocalEvent<PlantAnalyzerComponent, BoundUserInterfaceCheckRangeEvent>(OnUiRangeCheck);
        SubscribeLocalEvent<PlantAnalyzerComponent, BoundUIClosedEvent>(OnUiClosed);
        SubscribeLocalEvent<PlantAnalyzerComponent, PlantAnalyzerDoAfterEvent>(OnDoAfter);
        SubscribeLocalEvent<PlantAnalyzerComponent, ItemToggledEvent>(OnToggled);
        SubscribeLocalEvent<PlantAnalyzerComponent, DroppedEvent>(OnDropped);
        SubscribeLocalEvent<PlantAnalyzerComponent, EntGotInsertedIntoContainerMessage>(OnInserted);
    }

    [Dependency] private SharedDoAfterSystem _doAfter = default!;
    [Dependency] private ItemToggleSystem _toggle = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private PlantSystem _plant = default!;
    [Dependency] private BotanySystem _botany = default!;
    [Dependency] private SharedSolutionContainerSystem _solutions = default!;
    [Dependency] private INetManager _net = default!;
    [Dependency] private IGameTiming _timing = default!;

    private readonly Dictionary<EntityUid, EntityUid?> _active = [];

    private void OnSpeciesChanged(ref PlantSpeciesChangedEvent args)
    {
        ReplacePlantUi(args.OldPlant, args.NewPlant, args.NewPrototype);
    }

    private void OnAfterInteract(Entity<PlantAnalyzerComponent> ent, ref AfterInteractEvent args)
    {
        if (args.Handled || args.Target is not { } target || !args.CanReach)
            return;

        if (!TryAnalyze(ref target, args.User, out _))
        {
            if (HasComp<PlantTrayComponent>(target))
            {
                _popup.PopupPredicted(Loc.GetString("botany-analyzer-empty-tray"), target, args.User);
                args.Handled = true;
            }

            return;
        }

        args.Handled = _doAfter.TryStartDoAfter(new DoAfterArgs(EntityManager,
            args.User,
            ent.Comp.ScanDelay,
            new PlantAnalyzerDoAfterEvent(),
            ent,
            target: target,
            used: ent)
        {
            BreakOnMove = true,
            NeedHand = true,
        });
    }

    private void OnUiRangeCheck(Entity<PlantAnalyzerComponent> ent, ref BoundUserInterfaceCheckRangeEvent args)
    {
        if (args.Result == BoundUserInterfaceRangeResult.Fail || !args.UiKey.Equals(PlantAnalyzerUiKey.Key))
            return;

        if (ent.Comp.User is not { } user || args.Actor.Owner != user || ent.Comp.Target is not { } target
            || Deleted(target) || !_interaction.InRangeUnobstructed(user, target))
        {
            args.Result = BoundUserInterfaceRangeResult.Fail;
        }
    }

    private void OnUiClosed(Entity<PlantAnalyzerComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!args.UiKey.Equals(PlantAnalyzerUiKey.Key) || args.Actor != ent.Comp.User)
            return;

        Stop(ent);
    }

    private void OnDoAfter(Entity<PlantAnalyzerComponent> ent, ref PlantAnalyzerDoAfterEvent args)
    {
        if (args.Handled || args.Cancelled || args.Args.Target is not { } target)
            return;

        if (!TryAnalyze(ref target, args.Args.User, out var analyze))
            return;

        _audio.PlayPredicted(ent.Comp.ScanningEndSound, ent.Owner, args.Args.User);

        ent.Comp.Target = target;
        ent.Comp.Plant = analyze.PlantData;
        ent.Comp.PlantProtoId = analyze.PlantProtoId;
        ent.Comp.User = args.Args.User;
        Dirty(ent);

        _toggle.TryActivate(ent.Owner);
        _ui.OpenUi(ent.Owner, PlantAnalyzerUiKey.Key, args.Args.User);
        UpdateAnalyzerUi(ent);

        args.Handled = true;
    }

    private bool TryAnalyze(ref EntityUid target, EntityUid user, out PlantAnalyzerAttemptEvent analyze)
    {
        analyze = new PlantAnalyzerAttemptEvent(user);
        RaiseLocalEvent(target, ref analyze);
        if (!analyze.Handled)
            return false;

        target = analyze.Target ?? target;
        return true;
    }

    private void OnToggled(Entity<PlantAnalyzerComponent> ent, ref ItemToggledEvent args)
    {
        if (!args.Activated)
            Stop(ent, false);
    }

    private void OnDropped(Entity<PlantAnalyzerComponent> ent, ref DroppedEvent args)
    {
        Stop(ent);
    }

    private void OnInserted(Entity<PlantAnalyzerComponent> ent, ref EntGotInsertedIntoContainerMessage args)
    {
        Stop(ent);
    }

    /// <summary>
    /// Updates analyzers observing a plant that changed its species.
    /// </summary>
    [PublicAPI]
    public void ReplacePlantUi(EntityUid oldPlantUid, EntityUid newPlantUid, EntProtoId newPlantProto)
    {
        foreach (var analyzerUid in _active.Keys)
        {
            if (!TryComp<PlantAnalyzerComponent>(analyzerUid, out var analyzer) || analyzer.Target != oldPlantUid)
                continue;

            analyzer.Target = newPlantUid;
            analyzer.Plant = newPlantUid;
            analyzer.PlantProtoId = newPlantProto;
            Dirty(analyzerUid, analyzer);
            UpdateAnalyzerUi((analyzerUid, analyzer));
        }
    }

    private void UpdateAnalyzerUi(Entity<PlantAnalyzerComponent> ent)
    {
        if (_net.IsClient || ent.Comp.Target is not { } target || Deleted(target) ||
            !_ui.IsUiOpen(ent.Owner, PlantAnalyzerUiKey.Key))
            return;

        var state = BuildAnalyzerState(target, ent.Comp.Plant, ent.Comp.PlantProtoId, out var solution);
        _active[ent.Owner] = solution;
        if (_ui.TryGetUiState<BotanyAnalyzerState>(ent.Owner, PlantAnalyzerUiKey.Key, out var current) &&
            current.Matches(state))
            return;

        _ui.SetUiState(ent.Owner, PlantAnalyzerUiKey.Key, state);
    }

    private void OnShutdown(Entity<PlantAnalyzerComponent> ent, ref ComponentShutdown args)
    {
        _active.Remove(ent.Owner);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        if (_active.Count == 0)
            return;

        // Include the previous tick for changes made after the analyzer ran.
        var since = _timing.CurTick - 1;
        foreach (var (uid, solution) in _active)
        {
            if (!TryComp<PlantAnalyzerComponent>(uid, out var analyzer) ||
                analyzer.Target is not { } target || !_ui.IsUiOpen(uid, PlantAnalyzerUiKey.Key))
            {
                _active.Remove(uid);
                continue;
            }

            if (Deleted(target) || analyzer.Plant is { } source && Deleted(source))
            {
                Stop((uid, analyzer));
                continue;
            }

            if (Changed(target) || Changed(solution) || analyzer.Plant != target && Changed(analyzer.Plant) ||
                analyzer.Plant == target && _plant.TryGetTray(target, out var tray) && Changed(tray.Owner))
                UpdateAnalyzerUi((uid, analyzer));
        }

        bool Changed(EntityUid? uid) =>
            uid is { } id && (Deleted(id) || MetaData(id).EntityLastModifiedTick >= since);
    }

    private void Stop(Entity<PlantAnalyzerComponent> ent, bool deactivate = true)
    {
        if (ent.Comp.Target == null && ent.Comp.Plant == null && ent.Comp.PlantProtoId == null && ent.Comp.User == null)
            return;

        ent.Comp.Target = null;
        ent.Comp.Plant = null;
        ent.Comp.PlantProtoId = null;
        ent.Comp.User = null;
        Dirty(ent);
        if (deactivate)
            _toggle.TryDeactivate(ent.Owner);

        _ui.CloseUi(ent.Owner, PlantAnalyzerUiKey.Key);
        if (!_net.IsClient)
        {
            _active.Remove(ent.Owner);
            _ui.SetUiState(ent.Owner, PlantAnalyzerUiKey.Key, null);
        }
    }

    private BotanyAnalyzerState BuildAnalyzerState(EntityUid target, EntityUid? source, EntProtoId? prototype,
        out EntityUid? solutionUid)
    {
        solutionUid = null;
        var state = new BotanyAnalyzerState { Target = GetNetEntity(target) };
        if (TryComp<ProduceComponent>(target, out var produce))
        {
            state.IsProduce = true;
            if (_solutions.TryGetSolution(target, produce.TargetSolution, out var entity, out var solution))
            {
                solutionUid = entity.Value.Owner;
                state.HasComposition = true;
                foreach (var (reagent, amount) in solution.Contents)
                {
                    var id = reagent.Prototype;
                    state.Chemicals[id] = state.Chemicals.GetValueOrDefault(id) + amount;
                }
            }
        }

        if (source is { } snapshot && !HasComp<PlantComponent>(snapshot) ||
            !_botany.TryGetPlantComponent<PlantComponent>(source, prototype, out var plant))
            return state;

        state.Traits = GetTraits(plant);
        if (_botany.TryGetPlantComponent<PlantComponent>(null, prototype, out var original))
            state.Baseline = GetTraits(original);

        if (_botany.TryGetPlantComponent<PlantDataComponent>(source, prototype, out var data))
        {
            state.Name = data.Name.Id;
            foreach (var id in data.MutationPrototypes)
            {
                if (_botany.TryGetPlantComponent<PlantDataComponent>(null, id, out var mutation))
                    state.Candidates.Add(mutation.Name.Id);
            }
        }

        if (source is { } uid)
            state.Mutations.AddRange(_plant.GetPlantMutationDescriptions(uid).Select(m => m.Id));

        foreach (var mutation in plant.Mutations)
        {
            if (mutation.Description is { } description && !state.Mutations.Contains(description.Id))
                state.Mutations.Add(description.Id);
        }

        var multiplier = 1f;
        if (source == target && TryComp<PlantHolderComponent>(target, out var holder))
        {
            state.Growth = new AnalyzerGrowth(holder.Health, holder.Age, _plant.GetGrowthStageValue((target, plant)),
                plant.GrowthStages, _plant.GetNextHarvestAge((target, plant)), holder.ReadyForHarvest, holder.Dead,
                holder.MaxMutationLevel, holder.MutationMod, holder.MaxMutationMod);
            foreach (var (table, level) in holder.MutationLevels.OrderBy(entry => entry.Key.Id, StringComparer.Ordinal))
                state.MutationLevels.Add(new(table.Id, level));

            state.Warnings.AddRange(_plant.GetPlantHealthWarnings((target, plant)));
            state.Warnings.AddRange(_plant.GetPlantWarnings((target, holder), includeReadings: true));
            if (_plant.TryGetTray((target, plant), out var tray))
            {
                multiplier = tray.Comp.TrayConsumptionMultiplier;
                if (tray.Comp.WaterLevel <= 10)
                    state.Warnings.Add(new("botany-analyzer-low-water"));
                if (tray.Comp.NutritionLevel <= 5)
                    state.Warnings.Add(new("botany-analyzer-low-nutrients"));
            }
        }

        if (_botany.TryGetPlantComponent<PlantWeedPestComponent>(source, prototype, out var weeds) &&
            weeds.WeedDamageAmount > 0)
            state.Warnings.Add(new("botany-analyzer-weeds", WeedLimit: weeds.WeedTolerance));

        if (_botany.TryGetPlantComponent<PlantHarvestComponent>(source, prototype, out var harvest))
            state.Harvest = harvest.HarvestRepeat;

        _botany.TryGetPlantComponent<PlantAtmosphericComponent>(source, prototype, out var air);
        _botany.TryGetPlantComponent<PlantToxinsComponent>(source, prototype, out var toxins);
        _botany.TryGetPlantComponent<PlantGrowthComponent>(source, prototype, out var growth);
        state.Conditions = new AnalyzerConditions(air?.LowHeatTolerance, air?.HighHeatTolerance,
            air?.LowPressureTolerance, air?.HighPressureTolerance, toxins?.ToxinsTolerance,
            growth == null ? null : MathF.Max(0, growth.WaterConsumption * multiplier),
            growth == null ? null : MathF.Max(0, growth.NutrientConsumption * multiplier));

        if (_botany.TryGetPlantComponent<PlantConsumeExudeGasComponent>(source, prototype, out var gases))
        {
            foreach (var (gas, amount) in gases.ConsumeGasses)
            {
                if (amount > 0)
                    state.Consumed.Add(gas, amount);
            }

            foreach (var (gas, amount) in gases.ExudeGasses)
            {
                state.Exuded.Add(gas, SharedPlantConsumeExudeGasSystem.GetExudedAmount(
                    amount, plant.Potency, gases.ExudeGasses.Count));
            }
        }

        if (!state.IsProduce && _botany.TryGetPlantComponent<PlantChemicalsComponent>(source, prototype, out var chemicals))
        {
            state.HasComposition = true;
            foreach (var (id, quantity) in chemicals.Chemicals)
            {
                var amount = quantity.GetAmount(plant.Potency);
                if (amount > 0)
                    state.Chemicals.Add(id, amount);
            }
        }

        return state;
    }

    private static AnalyzerTraits GetTraits(PlantComponent plant) =>
        new(plant.Endurance, plant.Yield, plant.Lifespan, plant.Maturation, plant.Production, plant.Potency);
}
