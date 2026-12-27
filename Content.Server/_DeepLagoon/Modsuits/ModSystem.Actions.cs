using System.Linq;
using Content.Shared._DeepLagoon.Modsuits;
using Content.Shared._DeepLagoon.Radial;
using Content.Shared._Goobstation.Clothing;
using Content.Shared._Goobstation.Clothing.Components;
using Content.Shared._Goobstation.Clothing.Systems;
using Content.Shared.Actions;
using Content.Shared.Clothing.Components;
using Content.Shared.Clothing.EntitySystems;
using Content.Shared.DoAfter;
using Content.Shared.Wires;
using Robust.Shared.Audio;
using Robust.Shared.Utility;

namespace Content.Server._DeepLagoon.Modsuits;

public sealed partial class ModSystem
{
    [Dependency] private SharedDoAfterSystem _modDoAfter = default!;
    [Dependency] private MetaDataSystem _metadata = default!;

    private static readonly SoundSpecifier DeploySound = new SoundPathSpecifier("/Audio/Mecha/mechmove03.ogg");
    private static readonly string[] QuickEquipOrder = ["outerClothing", "head", "shoes", "gloves"];
    private static readonly string[] DeployOrder = ["head", "outerClothing", "gloves", "shoes"];

    private void InitializeActions()
    {
        SubscribeLocalEvent<ModControlComponent, ModSuitActionEvent>(OnSuitAction);
        SubscribeLocalEvent<ModControlComponent, ClothingDeploymentCompleteEvent>(OnDeploymentComplete);
        SubscribeLocalEvent<ModControlComponent, RadialSelection>(OnRadialSelection);
        SubscribeLocalEvent<ModModuleComponent, ModPinnedModuleEvent>(OnPinnedModule);
    }

    private void AddSuitActions(ModControlComponent control, ModLinkComponent link, GetItemActionsEvent args)
    {
        args.AddAction(ref control.QuickEquipAction, "ActionModQuickEquip");
        args.AddAction(ref control.DeployAction, "ActionModDeploy");
        args.AddAction(ref control.ActivateAction, "ActionModActivate");
        args.AddAction(ref control.ModuleAction, "ActionModModule");
        args.AddAction(ref link.Action, "ActionModPanel");
        args.AddAction(ref control.HardlightAction, "ActionModHardlight");
        args.AddAction(ref control.HardlightStyleAction, "ActionModHardlightStyle");
    }

    private void OnDeploymentComplete(Entity<ModControlComponent> suit, ref ClothingDeploymentCompleteEvent args)
    {
        _actions.SetIfBiggerCooldown(suit.Comp.QuickEquipAction, TimeSpan.FromSeconds(3));
    }

    private void OnSuitAction(Entity<ModControlComponent> suit, ref ModSuitActionEvent args)
    {
        var user = args.Performer;
        if (args.Handled || !IsWorn(suit, user) || !CanUse(suit, user))
            return;

        if (args.Kind == ModActionKind.QuickEquip &&
            (!TryComp<InstantActionComponent>(suit.Comp.QuickEquipAction, out var quick) || !_actions.ValidAction(quick)))
            return;

        args.Handled = true;
        switch (args.Kind)
        {
            case ModActionKind.QuickEquip:
                if (!args.Alternate)
                    ToggleFullSuit(suit, user);
                break;
            case ModActionKind.Deploy:
                if (!args.Alternate)
                    OpenRadial(suit, user, ModRadialMode.Parts);
                break;
            case ModActionKind.Activate:
                if (!args.Alternate)
                    ToggleSuit(suit, user);
                break;
            case ModActionKind.Module:
                OpenRadial(suit, user, args.Alternate ? ModRadialMode.PinModule : ModRadialMode.Module);
                break;
            case ModActionKind.Hardlight:
                if (args.Alternate)
                    ToggleAllHardlight(suit, user);
                else
                    OpenRadial(suit, user, ModRadialMode.Hardlight);
                break;
            case ModActionKind.HardlightStyle:
                OpenHardlightEditor(suit, user);
                break;
        }
    }

    private void OpenRadial(Entity<ModControlComponent> suit, EntityUid user, ModRadialMode mode)
    {
        suit.Comp.RadialMode = mode;
        var choices = GetRadialChoices(suit, user);
        if (choices.Count == 0)
        {
            _ui.CloseUi(suit.Owner, ModRadialKey.Key, user);
            return;
        }

        _ui.TryOpenUi(suit.Owner, ModRadialKey.Key, user);
        _ui.SetUiState(suit.Owner, ModRadialKey.Key, new AnchoredRadialState(GetNetEntity(user), GetNetEntity(user), choices.ToArray()));
    }

    private List<RadialChoice> GetRadialChoices(Entity<ModControlComponent> suit, EntityUid user)
    {
        var choices = new List<RadialChoice>();
        if (suit.Comp.RadialMode == ModRadialMode.Parts)
        {
            if (!TryComp<ToggleableClothingComponent>(suit, out var deployment))
                return choices;

            foreach (var part in GetSuitParts(deployment))
            {
                if (MetaData(part).EntityPrototype is not {} proto)
                    continue;

                var deployed = IsPartDeployed(deployment, user, part);
                var label = Loc.GetString(deployed ? "mod-radial-retract" : "mod-radial-deploy", ("part", Name(part)));
                choices.Add(new(GetNetEntity(part).Id, label, new SpriteSpecifier.EntityPrototype(proto.ID), deployed));
            }
        }
        else if (suit.Comp.RadialMode == ModRadialMode.Hardlight)
            AddHardlightChoices(suit, user, choices);
        else
        {
            foreach (var item in suit.Comp.Modules.ContainedEntities)
            {
                if (!TryComp<ModModuleComponent>(item, out var comp) || comp.Mode == ModModuleMode.Passive ||
                    MetaData(item).EntityPrototype is not {} proto)
                    continue;

                var pinned = IsPinned(comp, user);
                var label = suit.Comp.RadialMode == ModRadialMode.PinModule
                    ? Loc.GetString(pinned ? "mod-radial-pinned" : "mod-radial-pin", ("module", Name(item)))
                    : Name(item);
                choices.Add(new(GetNetEntity(item).Id, label, new SpriteSpecifier.EntityPrototype(proto.ID),
                    suit.Comp.RadialMode == ModRadialMode.PinModule ? pinned : comp.Active));
            }
        }

        return choices;
    }

    private void OnRadialSelection(Entity<ModControlComponent> suit, ref RadialSelection args)
    {
        var user = args.Actor;
        if (!Equals(args.UiKey, ModRadialKey.Key) || !IsWorn(suit, user) || !CanUse(suit, user))
            return;

        var choice = args.Choice;
        if (suit.Comp.RadialMode == ModRadialMode.Hardlight)
        {
            SelectHardlight(suit, user, choice);
            OpenRadial(suit, user, ModRadialMode.Hardlight);
            return;
        }

        if (!TryGetEntity(new NetEntity(choice), out var item))
            return;

        if (suit.Comp.RadialMode == ModRadialMode.Parts)
        {
            TogglePart(suit, user, item.Value);
            return;
        }

        if (!suit.Comp.Modules.Contains(item.Value) || !TryComp<ModModuleComponent>(item, out var module))
            return;

        if (suit.Comp.RadialMode == ModRadialMode.PinModule)
            PinModule((item.Value, module), user);
        else
            UseSelectedModule(suit, (item.Value, module), user);

        _ui.CloseUi(suit.Owner, ModRadialKey.Key, user);
        RefreshUi(suit);
    }

    private bool IsPinned(ModModuleComponent module, EntityUid? user)
    {
        return user != null && module.PinnedAction is {} id && !TerminatingOrDeleted(id) &&
               TryComp<InstantActionComponent>(id, out var action) && action.AttachedEntity == user;
    }

    private void PinModule(Entity<ModModuleComponent> module, EntityUid user)
    {
        if (module.Comp.Mode == ModModuleMode.Passive || IsPinned(module.Comp, user))
            return;

        if (module.Comp.PinnedAction is {} old && TerminatingOrDeleted(old))
            module.Comp.PinnedAction = null;

        if (!_actions.AddAction(user, ref module.Comp.PinnedAction, out var action, "ActionModPinnedModule", module))
            return;

        _actions.SetEntityIcon(module.Comp.PinnedAction.Value, module, action);
        RefreshPinnedAction(module.Comp);
        _metadata.SetEntityName(module.Comp.PinnedAction.Value, Name(module));
        _metadata.SetEntityDescription(module.Comp.PinnedAction.Value,
            Loc.GetString("mod-action-unpin", ("description", MetaData(module).EntityDescription)));
    }

    private void RefreshPinnedAction(ModModuleComponent module)
    {
        if (module.PinnedAction is {} action)
            _actions.SetToggled(action, module.Active);
    }

    private void UnpinModule(ModModuleComponent module)
    {
        if (module.PinnedAction is not {} action)
            return;

        module.PinnedAction = null;
        _actions.RemoveAction(action);
        QueueDel(action);
    }

    private void OnPinnedModule(Entity<ModModuleComponent> module, ref ModPinnedModuleEvent args)
    {
        if (args.Handled || module.Comp.Host is not {} host || !IsWorn(host, args.Performer) ||
            !TryComp<ModControlComponent>(host, out var suit) || !suit.Modules.Contains(module))
            return;

        args.Handled = true;
        if (args.Alternate)
            UnpinModule(module.Comp);
        else
            UseSelectedModule((host, suit), module, args.Performer);

        RefreshUi(host);
    }

    private void UseSelectedModule(Entity<ModControlComponent> suit, Entity<ModModuleComponent> module, EntityUid user)
    {
        if (!CanUse(suit, user) || module.Comp.Mode == ModModuleMode.Passive)
            return;

        suit.Comp.SelectedModule = module.Owner;
        if (module.Comp.Mode == ModModuleMode.Storage)
            ToggleModuleStorage(module, user);
        else if (IsSealed(suit) && HasCore(suit) && !IsSuitBusy(suit))
            UseModule(suit, module, user);
        else
            Notify(suit, user, "mod-activate-first");
    }

    private bool IsSuitBusy(Entity<ModControlComponent> suit)
    {
        return TryComp<SealableClothingControlComponent>(suit, out var seal) && seal.IsInProcess;
    }

    private static IEnumerable<EntityUid> GetSuitParts(ToggleableClothingComponent deployment, string[]? order = null)
    {
        foreach (var slot in order ?? DeployOrder)
        {
            foreach (var (part, partSlot) in deployment.ClothingUids)
            {
                if (partSlot == slot)
                    yield return part;
            }
        }
    }

    private bool IsPartDeployed(ToggleableClothingComponent deployment, EntityUid user, EntityUid part)
    {
        return ToggleableClothingSystem.TryGetAttachedSlot(deployment, part, out var slot) &&
               _inventory.TryGetSlotEntity(user, slot, out var equipped) && equipped == part;
    }

    private void TogglePart(Entity<ModControlComponent> suit, EntityUid user, EntityUid part)
    {
        if (IsSuitBusy(suit) || !TryComp<ToggleableClothingComponent>(suit, out var deployment) ||
            !GetSuitParts(deployment).Contains(part))
            return;

        var deploy = !IsPartDeployed(deployment, user, part);
        SetPartDeployment(suit, deployment, user, part, deploy);
        if (GetSuitParts(deployment).Any(piece => IsPartDeployed(deployment, user, piece) != deploy))
            OpenRadial(suit, user, ModRadialMode.Parts);
        else
            _ui.CloseUi(suit.Owner, ModRadialKey.Key, user);

        RefreshUi(suit);
    }

    private void ToggleFullSuit(Entity<ModControlComponent> suit, EntityUid user)
    {
        if (IsSuitBusy(suit) || !TryComp<ToggleableClothingComponent>(suit, out var clothing) ||
            !TryComp<SealableClothingControlComponent>(suit, out var seal) || seal.WearerEntity != user)
            return;

        _ui.CloseUi(suit.Owner, ModRadialKey.Key, user);
        var parts = GetSuitParts(clothing, QuickEquipOrder).Where(part => !TerminatingOrDeleted(part)).ToArray();
        var worn = parts.Count(part => IsPartDeployed(clothing, user, part));
        var complete = parts.Length == QuickEquipOrder.Length &&
            parts.Select(part => clothing.ClothingUids[part]).SequenceEqual(QuickEquipOrder);
        // An open but fully worn suit still folds. A broken set can only be stowed.
        var deploy = worn == 0 || complete && worn < parts.Length;
        if (deploy && !complete)
        {
            Notify(suit, user, "mod-quick-incomplete");
            return;
        }

        if (deploy && !seal.IsCurrentlySealed && !ReadyToSeal(suit, user))
            return;

        // Use the same timed steps for both directions. Each step moves exactly one slot.
        if (!deploy)
            System.Array.Reverse(parts);

        // Each timed step already plays its own motor sound.
        _seal.TryStartSealToggleProcess((suit.Owner, seal), user, parts, stow: !deploy);
    }

    private bool ReadyToSeal(Entity<ModControlComponent> suit, EntityUid user)
    {
        if (!HasCore(suit))
        {
            Notify(suit, user, "mod-core-missing");
            return false;
        }
        if (!TryComp<SealableClothingRequiresPowerComponent>(suit, out var power))
            return true;

        if (TryComp<WiresPanelComponent>(suit, out var panel) && panel.Open)
            Notify(suit, user, power.ClosePanelFirstPopup);
        else if (!_power.HasDrawCharge(suit) || !_power.HasActivatableCharge(suit))
            Notify(suit, user, power.NotPoweredPopup);
        else
            return true;
        return false;
    }

    private void SetPartDeployment(Entity<ModControlComponent> suit, ToggleableClothingComponent deployment,
        EntityUid user, EntityUid part, bool deploy)
    {
        if (!_deployment.SetPartDeployed(user, (suit.Owner, deployment), part, deploy))
            return;

        if (TryComp<SealableClothingComponent>(part, out var seal))
            _seal.SetPartSeal((part, seal), deploy && IsSealed(suit));

        _audio.PlayPvs(DeploySound, suit.Owner);
        RefreshHardlight(suit, user);
        RefreshSuitActionIcons(suit);
    }

    private void RefreshSuitActionIcons(Entity<ModControlComponent> suit)
    {
        var deployed = _deployment.GetAttachedToggleStatus(suit) == ToggleableClothingAttachedStatus.AllToggled;
        var active = IsSealed(suit);
        _actions.SetToggled(suit.Comp.QuickEquipAction, deployed);
        _actions.SetToggled(suit.Comp.DeployAction, deployed);
        _actions.SetToggled(suit.Comp.ActivateAction, active);
        _modAppearance.SetData(suit.Owner, SealableClothingVisuals.Sealed, active && deployed);
        _actions.SetToggled(suit.Comp.HardlightAction, suit.Comp.HardlightParts != ModHardlightParts.None);
    }
}

public enum ModRadialMode : byte
{
    Parts,
    Module,
    PinModule,
    Hardlight,
}
