using Content.Shared._Goobstation.Clothing.Components;
using Content.Shared.ActionBlocker;
using Content.Shared.Actions;
using Content.Shared.Clothing;
using Content.Shared.Clothing.Components;
using Content.Shared.Clothing.EntitySystems;
using Content.Shared.DoAfter;
using Content.Shared.IdentityManagement;
using Content.Shared.Interaction;
using Content.Shared.Item.ItemToggle;
using Content.Shared.Popups;
using Content.Shared.PowerCell;
using Content.Shared.Verbs;
using Content.Shared.Wires;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Network;
using Robust.Shared.Serialization;
using Robust.Shared.Utility;

namespace Content.Shared._Goobstation.Clothing.Systems;

/// <summary>
///     System used for sealable clothing (like modsuits)
/// </summary>
public abstract partial class SharedSealableClothingSystem : EntitySystem
{
    [Dependency] private INetManager _netManager = default!;
    [Dependency] private ActionBlockerSystem _actionBlockerSystem = default!;
    [Dependency] private ActionContainerSystem _actionContainerSystem = default!;
    [Dependency] private ComponentTogglerSystem _componentTogglerSystem = default!;
    [Dependency] private SharedActionsSystem _actionsSystem = default!;
    [Dependency] private SharedAppearanceSystem _appearanceSystem = default!;
    [Dependency] private SharedAudioSystem _audioSystem = default!;
    [Dependency] private SharedDoAfterSystem _doAfterSystem = default!;
    [Dependency] private SharedInteractionSystem _interactionSystem = default!;
    [Dependency] private SharedPopupSystem _popupSystem = default!;
    [Dependency] private SharedPowerCellSystem _powerCellSystem = default!;
    [Dependency] private ToggleableClothingSystem _toggleableSystem = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<SealableClothingComponent, ClothingPartSealCompleteEvent>(OnPartSealingComplete);

        SubscribeLocalEvent<SealableClothingControlComponent, ClothingControlSealCompleteEvent>(OnControlSealingComplete);
        SubscribeLocalEvent<SealableClothingControlComponent, ClothingGotEquippedEvent>(OnControlEquip);
        SubscribeLocalEvent<SealableClothingControlComponent, ClothingGotUnequippedEvent>(OnControlUnequip);
        SubscribeLocalEvent<SealableClothingControlComponent, ComponentRemove>(OnControlRemove);
        SubscribeLocalEvent<SealableClothingControlComponent, GetItemActionsEvent>(OnControlGetItemActions);
        SubscribeLocalEvent<SealableClothingControlComponent, GetVerbsEvent<Verb>>(OnEquipmentVerb);
        SubscribeLocalEvent<SealableClothingControlComponent, MapInitEvent>(OnControlMapInit);
        SubscribeLocalEvent<SealableClothingControlComponent, SealClothingDoAfterEvent>(OnSealClothingDoAfter);
        SubscribeLocalEvent<SealableClothingControlComponent, SealClothingEvent>(OnControlSealEvent);
        //SubscribeLocalEvent<SealableClothingControlComponent, StartSealingProcessDoAfterEvent>(OnStartSealingDoAfter);
        SubscribeLocalEvent<SealableClothingControlComponent, ToggleClothingAttemptEvent>(OnToggleClothingAttempt);
    }

    #region Events

    /// <summary>
    /// Toggles components on part when suit complete sealing process
    /// </summary>
    /// <param name="part"></param>
    /// <param name="args"></param>
    private void OnPartSealingComplete(Entity<SealableClothingComponent> part, ref ClothingPartSealCompleteEvent args)
    {
        _componentTogglerSystem.ToggleComponent(part, args.IsSealed);
    }

    /// <summary>
    ///     Toggles components on control when suit complete sealing process
    /// </summary>
    private void OnControlSealingComplete(Entity<SealableClothingControlComponent> control, ref ClothingControlSealCompleteEvent args)
    {
        _componentTogglerSystem.ToggleComponent(control, args.IsSealed);
    }

    /// <summary>
    /// Add/Remove wearer on clothing equip/unequip
    /// </summary>
    private void OnControlEquip(Entity<SealableClothingControlComponent> control, ref ClothingGotEquippedEvent args)
    {
        control.Comp.WearerEntity = args.Wearer;
        Dirty(control);
    }

    private void OnControlUnequip(Entity<SealableClothingControlComponent> control, ref ClothingGotUnequippedEvent args)
    {
        ResetSeal(control);
        control.Comp.WearerEntity = null;
        Dirty(control);
    }

    /// <summary>
    /// Removes seal action on component remove
    /// </summary>
    private void OnControlRemove(Entity<SealableClothingControlComponent> control, ref ComponentRemove args)
    {
        var comp = control.Comp;

        _actionsSystem.RemoveAction(comp.SealActionEntity);
    }

    /// <summary>
    /// Ensures seal action to wearer when it equip the seal control
    /// </summary>
    private void OnControlGetItemActions(Entity<SealableClothingControlComponent> control, ref GetItemActionsEvent args)
    {
        var (uid, comp) = control;

        if (comp.SealActionEntity == null || args.SlotFlags != comp.RequiredControlSlot)
            return;

        args.AddAction(comp.SealActionEntity.Value);
    }

    /// <summary>
    /// Adds unsealing verbs to sealing control allowing other users to unseal/seal clothing via stripping
    /// </summary>
    private void OnEquipmentVerb(Entity<SealableClothingControlComponent> control, ref GetVerbsEvent<Verb> args)
    {
        var (uid, comp) = control;
        var user = args.User;

        if (!args.CanComplexInteract)
            return;

        // Since sealing control in wearer's container system just won't show verb on args.CanAccess
        if (!_interactionSystem.InRangeUnobstructed(user, uid))
            return;

        if (comp.WearerEntity == null ||
            comp.WearerEntity != user && _actionBlockerSystem.CanInteract(comp.WearerEntity.Value, null))
            return;

        var verbIcon = comp.IsCurrentlySealed ?
            new SpriteSpecifier.Texture(new("/Textures/Interface/VerbIcons/unlock.svg.192dpi.png")) :
            new SpriteSpecifier.Texture(new("/Textures/Interface/VerbIcons/lock.svg.192dpi.png"));

        var verb = new Verb()
        {
            Icon = verbIcon,
            Priority = 5,
            Text = Loc.GetString(comp.VerbText),
            Act = () => TryStartSealToggleProcess(control, user)
        };

        /* This should make as do after to start unsealing of suit with verb, but, for some reason i couldn't figure out, it ends with doAfter enumerator change exception
         *  Would be nice if some can fix this, yet unsealing will be possible only on incapacitated wearers
        if (args.User == comp.WearerEntity)
        {
            verb.Act = () => TryStartSealToggleProcess(control);
        }
        else
        {
            var doAfterArgs = new DoAfterArgs(EntityManager, args.User, comp.NonWearerSealingTime, new StartSealingProcessDoAfterEvent(), uid)
            {
                RequireCanInteract = true,
                BreakOnMove = true,
                BlockDuplicate = true
            };
            verb.Act = () => _doAfterSystem.TryStartDoAfter(doAfterArgs);
        }*/

        args.Verbs.Add(verb);
    }

    /// <summary>
    /// Ensure actionEntity on map init
    /// </summary>
    private void OnControlMapInit(Entity<SealableClothingControlComponent> control, ref MapInitEvent args)
        => RestoreRuntimeState(control);

    /// <summary>Saved actions/wearer IDs are process-local. Keep the saved seal and rebuild its action only.</summary>
    public void RestoreRuntimeState(Entity<SealableClothingControlComponent> control)
    {
        var (uid, comp) = control;
        if (!Exists(comp.WearerEntity))
            comp.WearerEntity = null;
        if (comp.SealAction is {} action)
            _actionContainerSystem.EnsureAction(uid, ref comp.SealActionEntity, action);
        Dirty(control);
    }

    /* This should make as do after to start unsealing of suit with verb, but, for some reason i couldn't figure out, it ends with doAfter enumerator change exception
     * Would be nice if some can fix this, yet unsealing will be possible only on incapacitated wearers
    private void OnStartSealingDoAfter(Entity<SealableClothingControlComponent> control, ref StartSealingProcessDoAfterEvent args)
    {
        if (args.Cancelled)
            return;

        TryStartSealToggleProcess(control);
    }*/

    /// <summary>
    /// Trying to start sealing on action. It'll notify wearer if process already started
    /// </summary>
    private void OnControlSealEvent(Entity<SealableClothingControlComponent> control, ref SealClothingEvent args)
    {
        var (uid, comp) = control;

        if (!_actionBlockerSystem.CanInteract(args.Performer, null))
            return;

        if (comp.IsInProcess)
        {
            if (comp.IsCurrentlySealed)
            {
                _popupSystem.PopupClient(Loc.GetString(comp.SealedInProcessToggleFailPopup), uid, args.Performer);
                _audioSystem.PlayPredicted(comp.FailSound, uid, args.Performer);
            }
            else
            {
                _popupSystem.PopupClient(Loc.GetString(comp.UnsealedInProcessToggleFailPopup), uid, args.Performer);
                _audioSystem.PlayPredicted(comp.FailSound, uid, args.Performer);
            }

            return;
        }

        TryStartSealToggleProcess(control, args.Performer);
    }

    /// <summary>
    /// Toggle seal on one part and starts same process on next part
    /// </summary>
    private void OnSealClothingDoAfter(Entity<SealableClothingControlComponent> control, ref SealClothingDoAfterEvent args)
    {
        var comp = control.Comp;
        if (!comp.IsInProcess || args.Handled || comp.ActiveSealStep != args.DoAfter.Id.Index)
            return;

        comp.ActiveSealStep = null;
        if (args.Cancelled)
        {
            CancelSealCycle(control);
            return;
        }

        if (args.Target == control.Owner)
        {
            FinishSealCycle(control);
            return;
        }

        if (args.Target is not {} part || !TryComp<SealableClothingComponent>(part, out var clothing) ||
            comp.Deployment != null && !TryDeployStep(control, part) ||
            comp.Deployment == null && comp.AllowPartialActivation && !comp.IsCurrentlySealed &&
            Transform(part).ParentUid != comp.WearerEntity)
        {
            CancelSealCycle(control);
            return;
        }

        SetPartSeal((part, clothing), TargetSealState(comp));
        _audioSystem.PlayPvs(clothing.IsSealed ? clothing.SealUpSound : clothing.SealDownSound, control.Owner);
        NextSealProcess(control);
    }

    /// <summary>
    /// Prevents clothing from toggling if it's sealed or in sealing process
    /// </summary>
    private void OnToggleClothingAttempt(Entity<SealableClothingControlComponent> control, ref ToggleClothingAttemptEvent args)
    {
        var (uid, comp) = control;

        // Only the controller can move a part synchronously between two lock steps.
        if (comp.IsInProcess && comp.Deployment != null && comp.ActiveSealStep == null &&
            args.ControlledDeployment && args.User == comp.WearerEntity)
            return;

        // Popup if currently sealing
        if (comp.IsInProcess)
        {
            _popupSystem.PopupClient(Loc.GetString(comp.UnsealedInProcessToggleFailPopup), uid, args.User);
            _audioSystem.PlayPredicted(comp.FailSound, uid, args.User);
            args.Cancel();

            return;
        }

        // Popup if sealed, but not in process
        if (comp.IsCurrentlySealed && !(comp.AllowPartialActivation && args.ControlledDeployment))
        {
            _popupSystem.PopupClient(Loc.GetString(comp.CurrentlySealedToggleFailPopup), uid, args.User);
            _audioSystem.PlayPredicted(comp.FailSound, uid, args.User);
            args.Cancel();

            return;
        }

        return;
    }
    #endregion

    /// <summary>
    ///     Tries to start sealing process
    /// </summary>
    /// <param name="control"></param>
    /// <returns></returns>
    public bool TryStartSealToggleProcess(Entity<SealableClothingControlComponent> control, EntityUid? user = null,
        EntityUid[]? partOrder = null, bool stow = false)
    {
        var (uid, comp) = control;

        // Prevent sealing/unsealing if modsuit don't have wearer or already started process
        if (comp.WearerEntity == null || comp.IsInProcess)
            return false;

        if (user == null)
            user = comp.WearerEntity;

        if (stow && partOrder == null || partOrder != null &&
            (_netManager.IsClient || !comp.AllowPartialActivation || user != comp.WearerEntity))
            return false;

        var ev = new ClothingSealAttemptEvent(user.Value, stow);
        RaiseLocalEvent(control, ev);

        if (ev.Cancelled)
            return false;

        // For sealing: All parts required to be toggled
        // For unsealing: Only check currently available parts (more lenient for limb loss)
        if (!comp.IsCurrentlySealed)
        {
            var status = _toggleableSystem.GetAttachedToggleStatus(uid);
            if (partOrder == null && status == ToggleableClothingAttachedStatus.NoneToggled ||
                !comp.AllowPartialActivation && status != ToggleableClothingAttachedStatus.AllToggled)
            {
                _popupSystem.PopupClient(Loc.GetString(comp.ToggleFailedPopup), uid, user);
                _audioSystem.PlayPredicted(comp.FailSound, uid, user);
                return false;
            }
        }
        else
        {
            // Unsealing: Allow if we have any parts to unseal (more lenient)
            var toggleStatus = _toggleableSystem.GetAttachedToggleStatus(uid);
            if (!comp.AllowPartialActivation && toggleStatus == ToggleableClothingAttachedStatus.NoneToggled)
            {
                _popupSystem.PopupClient(Loc.GetString(comp.ToggleFailedPopup), uid, user);
                _audioSystem.PlayPredicted(comp.FailSound, uid, user);
                return false;
            }
        }

        // Trying to get all clothing to seal/unseal
        var sealeableList = _toggleableSystem.GetAttachedClothingsList(uid);
        if (sealeableList == null)
            return false;

        if (partOrder != null)
        {
            // Validate the permutation against this control's own parts before moving anything.
            if (partOrder.Length != sealeableList.Count)
                return false;
            foreach (var part in partOrder)
            {
                if (!sealeableList.Remove(part))
                    return false;
            }
            sealeableList.AddRange(partOrder);
        }

        foreach (var sealeable in sealeableList)
        {
            if (!HasComp<SealableClothingComponent>(sealeable))
            {
                _popupSystem.PopupEntity(Loc.GetString(comp.ToggleFailedPopup), uid);
                _audioSystem.PlayPredicted(comp.FailSound, uid, user);

                comp.ProcessQueue.Clear();
                Dirty(control);

                return false;
            }

            if (!comp.AllowPartialActivation || partOrder != null && !stow ||
                Transform(sealeable).ParentUid == comp.WearerEntity)
                comp.ProcessQueue.Enqueue(GetNetEntity(sealeable));
        }

        if (partOrder != null)
            comp.Deployment = (partOrder.Length, stow, new List<EntityUid>(partOrder.Length));
        comp.IsInProcess = true;
        Dirty(control);

        NextSealProcess(control);

        return true;
    }

    private static bool TargetSealState(SealableClothingControlComponent comp)
    {
        return comp.Deployment is {} plan ? !plan.Stowing : !comp.IsCurrentlySealed;
    }

    private bool TryDeployStep(Entity<SealableClothingControlComponent> control, EntityUid part)
    {
        if (control.Comp.Deployment is not {} deployment || control.Comp.WearerEntity is not {} user ||
            !TryComp<ToggleableClothingComponent>(control, out var parts) ||
            parts.ClothingUids.Count != deployment.Count || !ToggleableClothingSystem.TryGetAttachedSlot(parts, part, out _))
            return false;

        // Access, power and the core can change while a lock is moving.
        var attempt = new ClothingSealAttemptEvent(user, deployment.Stowing);
        RaiseLocalEvent(control, attempt);
        if (attempt.Cancelled)
            return false;

        var worn = Transform(part).ParentUid == user;
        if (worn && !deployment.Stowing)
            return true;
        if (!worn && deployment.Stowing ||
            !_toggleableSystem.SetPartDeployed(user, (control.Owner, parts), part, !deployment.Stowing))
            return false;

        deployment.Moved.Add(part);
        return true;
    }

    private void RollBackDeployment(Entity<SealableClothingControlComponent> control)
    {
        var comp = control.Comp;
        var deployment = comp.Deployment;
        comp.Deployment = null;
        if (deployment is not {} plan || comp.WearerEntity is not {} wearer ||
            !TryComp<ToggleableClothingComponent>(control, out var parts))
            return;

        for (var i = plan.Moved.Count - 1; i >= 0; i--)
        {
            var part = plan.Moved[i];
            if (!TerminatingOrDeleted(part))
                _toggleableSystem.SetPartDeployed(wearer, (control.Owner, parts), part, plan.Stowing);
        }
    }

    /// <summary>Opens the control and its attached parts, including any partially completed seal.</summary>
    public void ResetSeal(Entity<SealableClothingControlComponent> control, bool preserveStow = false)
    {
        var comp = control.Comp;
        if (!comp.IsInProcess && !comp.IsCurrentlySealed)
            return;

        // A power failure opens every lock immediately. Folding the open parts needs no power.
        var keepFolding = preserveStow && comp.IsStowing;
        if (!keepFolding)
        {
            comp.IsInProcess = false;
            comp.ProcessQueue.Clear();
            if (comp.ActiveSealStep is {} step)
            {
                comp.ActiveSealStep = null;
                _doAfterSystem.Cancel(control, step);
            }
        }

        foreach (var part in _toggleableSystem.GetAttachedClothingsList(control) ?? [])
        {
            if (TryComp<SealableClothingComponent>(part, out var clothing))
                SetPartSeal((part, clothing), false);
        }

        if (!keepFolding)
            RollBackDeployment(control);
        if (comp.IsCurrentlySealed)
            SetControlSeal(control, false);
        else
            Dirty(control);
    }

    private void CancelSealCycle(Entity<SealableClothingControlComponent> control)
    {
        if (!control.Comp.AllowPartialActivation || control.Comp.Deployment != null)
        {
            ResetSeal(control);
            return;
        }

        control.Comp.ProcessQueue.Clear();
        control.Comp.IsInProcess = false;
        foreach (var part in _toggleableSystem.GetAttachedClothingsList(control) ?? [])
        {
            if (TryComp<SealableClothingComponent>(part, out var clothing))
                SetPartSeal((part, clothing), control.Comp.IsCurrentlySealed && Transform(part).ParentUid == control.Comp.WearerEntity);
        }
        Dirty(control);
    }

    public void SetPartSeal(Entity<SealableClothingComponent> part, bool sealedState)
    {
        if (part.Comp.IsSealed == sealedState)
            return;

        part.Comp.IsSealed = sealedState;
        Dirty(part);
        _appearanceSystem.SetData(part.Owner, SealableClothingVisuals.Sealed, sealedState);

        var ev = new ClothingPartSealCompleteEvent(sealedState);
        RaiseLocalEvent(part.Owner, ref ev);
    }

    private void SetControlSeal(Entity<SealableClothingControlComponent> control, bool sealedState)
    {
        control.Comp.IsCurrentlySealed = sealedState;
        var ev = new ClothingControlSealCompleteEvent(sealedState);
        RaiseLocalEvent(control.Owner, ref ev);
        _appearanceSystem.SetData(control.Owner, SealableClothingVisuals.Sealed, sealedState &&
            (!control.Comp.AllowPartialActivation ||
             _toggleableSystem.GetAttachedToggleStatus(control.Owner) == ToggleableClothingAttachedStatus.AllToggled));
        Dirty(control);
    }

    private void NextSealProcess(Entity<SealableClothingControlComponent> control)
    {
        var (uid, comp) = control;

        // Finish sealing process
        if (comp.ProcessQueue.Count == 0)
        {
            if (comp.FinalSealingTime > TimeSpan.Zero)
                StartSealStep(control, uid, comp.FinalSealingTime);
            else
                FinishSealCycle(control);
            return;
        }

        var processingPart = GetEntity(comp.ProcessQueue.Dequeue());
        Dirty(control);

        if (!TryComp<SealableClothingComponent>(processingPart, out var sealableComponent))
        {
            // For unsealing, if a part is missing, just skip it instead of failing
            if (comp.IsCurrentlySealed)
            {
                NextSealProcess(control);
                return;
            }

            _popupSystem.PopupClient(Loc.GetString(comp.ToggleFailedPopup), uid, comp.WearerEntity);
            _audioSystem.PlayPredicted(comp.FailSound, uid, comp.WearerEntity);

            ResetSeal(control);
            return;
        }

        // Even an open piece needs its own step to fold into the pack.
        if (!comp.IsStowing && sealableComponent.IsSealed == TargetSealState(comp))
        {
            NextSealProcess(control);
            return;
        }

        if (!StartSealStep(control, processingPart, comp.PartSealingTime ?? sealableComponent.SealingTime) || _netManager.IsClient)
            return;

        // The moving parts and their sounds already show progress during quick equip.
        // Four overlapping lock messages would obscure the wearer.
        if (comp.Deployment != null)
            return;

        _popupSystem.PopupEntity(Loc.GetString(comp.IsCurrentlySealed ? sealableComponent.SealDownPopup : sealableComponent.SealUpPopup,
            ("partName", Identity.Name(processingPart, EntityManager))), uid, comp.WearerEntity!.Value);
    }

    private void FinishSealCycle(Entity<SealableClothingControlComponent> control)
    {
        var comp = control.Comp;
        var sealedState = TargetSealState(comp);
        var completedDeployment = comp.Deployment != null;
        comp.IsInProcess = false;
        comp.Deployment = null;
        if (comp.IsCurrentlySealed == sealedState)
        {
            // Folding an open suit or completing a powered partial suit does not toggle power.
            Dirty(control);
        }
        else
        {
            if (comp.WearerEntity is {} wearer)
                _audioSystem.PlayEntity(sealedState ? comp.SealCompleteSound : comp.UnsealCompleteSound, wearer, control.Owner);

            SetControlSeal(control, sealedState);
        }

        if (completedDeployment)
        {
            var ev = new ClothingDeploymentCompleteEvent();
            RaiseLocalEvent(control.Owner, ref ev);
        }
    }

    private bool StartSealStep(Entity<SealableClothingControlComponent> control, EntityUid part, TimeSpan duration)
    {
        var (uid, comp) = control;
        var doAfterArgs = new DoAfterArgs(EntityManager, uid, duration, new SealClothingDoAfterEvent(), uid, target: part, showTo: comp.WearerEntity)
        {
            NeedHand = false,
            RequireCanInteract = false,
        };

        // Checking for client here to skip first process popup spam that happens. Predicted popups don't work here because doafter starts on sealable control, not on player.
        if (!_doAfterSystem.TryStartDoAfter(doAfterArgs, out var doAfter))
        {
            CancelSealCycle(control);
            return false;
        }

        comp.ActiveSealStep = doAfter.Value.Index;
        Dirty(control);
        return true;
    }
}

[Serializable, NetSerializable]
public sealed partial class SealClothingDoAfterEvent : SimpleDoAfterEvent
{
}

[Serializable, NetSerializable]
public sealed partial class StartSealingProcessDoAfterEvent : SimpleDoAfterEvent
{
}

public sealed partial class SealClothingEvent : InstantActionEvent
{
}

/// <summary>
///     Raises on control when clothing finishes it's sealing or unsealing process
/// </summary>
[ByRefEvent]
public readonly record struct ClothingControlSealCompleteEvent(bool IsSealed)
{
    public readonly bool IsSealed = IsSealed;
}

/// <summary>
///     Raises on part when clothing finishes it's sealing or unsealing process
/// </summary>
[ByRefEvent]
public readonly record struct ClothingPartSealCompleteEvent(bool IsSealed)
{
    public readonly bool IsSealed = IsSealed;
}

/// <summary>Raised after a timed equip or stow completes successfully.</summary>
[ByRefEvent]
public readonly record struct ClothingDeploymentCompleteEvent;

public sealed partial class ClothingSealAttemptEvent : CancellableEntityEventArgs
{
    public EntityUid User;

    public readonly bool Stowing;

    public ClothingSealAttemptEvent(EntityUid user, bool stowing = false)
    {
        User = user;
        Stowing = stowing;
    }
}
