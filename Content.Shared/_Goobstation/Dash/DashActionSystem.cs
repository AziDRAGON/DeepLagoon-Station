// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.ActionBlocker;
using Content.Shared.Emoting;
using Content.Shared.Actions;
using Content.Shared.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Systems;
using Content.Shared.Gravity;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Events;
using Content.Shared.Throwing;

namespace Content.Shared._Goobstation.Dash;

public sealed partial class DashActionSystem : EntitySystem
{
    [Dependency] private ActionBlockerSystem _blocker = default!;
    [Dependency] private SharedActionsSystem _actions = default!;
    [Dependency] private SharedGravitySystem _gravity = default!;
    [Dependency] private ThrowingSystem _throwing = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private StaminaSystem _stamina = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<DashActionEvent>(OnDashAction);

        SubscribeLocalEvent<DashActionComponent, UpdateCanMoveEvent>(OnUpdateCanMove);
        SubscribeLocalEvent<DashActionComponent, ThrowDoHitEvent>(OnDashEnd);
        SubscribeLocalEvent<DashActionComponent, StopThrowEvent>(OnDashEnd);
        SubscribeLocalEvent<DashActionComponent, ThrownEvent>(OnDashEnd);
        SubscribeLocalEvent<DashActionComponent, ComponentStartup>(OnComponentStartup);
        SubscribeLocalEvent<DashActionComponent, ComponentShutdown>(OnComponentShutdown);
    }

    private void OnDashAction(DashActionEvent args)
    {
        if (args.Handled)
            return;

        if (args.NeedsGravity && _gravity.IsWeightless(args.Performer))
            return;

        args.Handled = true;
        var vec = (_transform.ToMapCoordinates(args.Target).Position -
                   _transform.GetMapCoordinates(args.Performer).Position).Normalized() * args.Distance;

        var speed = args.Speed;

        if (args.AffectedBySpeed && TryComp<MovementSpeedModifierComponent>(args.Performer, out var speedcomp))
        {
            vec *= speedcomp.CurrentSprintSpeed / speedcomp.BaseSprintSpeed;
            speed *= speedcomp.CurrentSprintSpeed / speedcomp.BaseSprintSpeed;
        }

        _throwing.TryThrow(args.Performer, vec, baseThrowSpeed: speed, pushbackRatio: 0, recoil: false, animated: false);

        // Air control applies walking friction even while the wearer is being thrown.
        if (TryComp<DashActionComponent>(args.Performer, out var dash) && dash.PreserveMomentum &&
            HasComp<ThrownItemComponent>(args.Performer))
        {
            dash.Dashing = true;
            _blocker.UpdateCanMove(args.Performer);
        }

        if (args.StaminaDrain != null)
            _stamina.TakeStaminaDamage(args.Performer, args.StaminaDrain.Value, visual: false, immediate: false);

        if (args.Emote != null && TryComp<AnimatedEmotesComponent>(args.Performer, out var emotes))
        {
            emotes.Emote = args.Emote;
            Dirty(args.Performer, emotes);
        }
    }

    private void OnUpdateCanMove(Entity<DashActionComponent> ent, ref UpdateCanMoveEvent args)
    {
        if (ent.Comp.Dashing)
            args.Cancel();
    }

    // A new throw replaces the old one without raising StopThrowEvent.
    private void OnDashEnd<T>(Entity<DashActionComponent> ent, ref T args)
    {
        if (!ent.Comp.Dashing)
            return;

        ent.Comp.Dashing = false;
        _blocker.UpdateCanMove(ent);
    }

    private void OnComponentStartup(EntityUid uid, DashActionComponent comp, ref ComponentStartup args)
    {
        // A saved action is already present when a space region is restored. All
        // components on this entity have been initialized by startup, including
        // its action container; during ComponentInit that container may not exist.
        if (comp.ActionProto != null && TryComp<ActionsContainerComponent>(uid, out var container))
        {
            foreach (var action in container.Container.ContainedEntities)
            {
                if (MetaData(action).EntityPrototype?.ID != comp.ActionProto)
                    continue;

                // A detached action stays in the container with its original cooldown.
                if (comp.PreserveMomentum && _actions.TryGetActionData(action, out var data) && data.AttachedEntity == null)
                    _actions.AddAction(uid, action, uid, action: data, containerComp: container);

                comp.ActionUid = action;
                return;
            }
        }

        comp.ActionUid = _actions.AddAction(uid, comp.ActionProto);
    }

    private void OnComponentShutdown(EntityUid uid, DashActionComponent comp, ref ComponentShutdown args)
    {
        OnDashEnd((uid, comp), ref args);
        _actions.RemoveAction(comp.ActionUid);
    }
}
