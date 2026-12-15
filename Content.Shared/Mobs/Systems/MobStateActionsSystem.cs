using Content.Shared.Actions;
using Content.Shared.Mobs.Components;

namespace Content.Shared.Mobs.Systems;

/// <summary>
///     Adds and removes defined actions when a mob's <see cref="MobState"/> changes.
/// </summary>
public sealed partial class MobStateActionsSystem : EntitySystem
{
    [Dependency] private SharedActionsSystem _actions = default!;

    /// <inheritdoc/>
    public override void Initialize()
    {
        SubscribeLocalEvent<MobStateActionsComponent, MobStateChangedEvent>(OnMobStateChanged);
        SubscribeLocalEvent<MobStateComponent, ComponentInit>(OnMobStateComponentInit);
    }

    private void OnMobStateChanged(EntityUid uid, MobStateActionsComponent component, MobStateChangedEvent args)
    {
        ComposeActions(uid, component, args.NewMobState);
    }

    private void OnMobStateComponentInit(EntityUid uid, MobStateComponent component, ComponentInit args)
    {
        if (!TryComp<MobStateActionsComponent>(uid, out var mobStateActionsComp))
            return;

        // MobState starts as Alive when loading, before MobThresholds restores
        // the saved health state at startup. Its saved actions still belong to
        // the deserializer's graph and must not be deleted for that temporary state.
        if (mobStateActionsComp.GrantedActions.Count > 0)
            return;

        ComposeActions(uid, mobStateActionsComp, component.CurrentState);
    }

    /// <summary>
    /// Adds or removes actions from a mob based on mobstate.
    /// </summary>
    private void ComposeActions(EntityUid uid, MobStateActionsComponent component, MobState newMobState)
    {
        if (!TryComp<ActionsComponent>(uid, out var action))
            return;

        var toGrant = component.Actions.TryGetValue(newMobState, out var prototypes)
            ? new List<string>(prototypes)
            : new List<string>();
        var retained = new List<EntityUid>();
        foreach (var act in component.GrantedActions)
        {
            if (TerminatingOrDeleted(act))
                continue;

            // Reuse actions restored with the mob, including their saved state.
            // Replacing them here deletes entities the incremental loader has
            // yet to initialize and later validate before publishing the region.
            var index = TryComp<MetaDataComponent>(act, out var metadata) && metadata.EntityPrototype is { } prototype
                ? toGrant.IndexOf(prototype.ID)
                : -1;
            if (index >= 0)
            {
                retained.Add(act);
                toGrant.RemoveAt(index);
                continue;
            }

            Del(act);
        }
        component.GrantedActions.Clear();
        component.GrantedActions.AddRange(retained);

        foreach (var id in toGrant)
        {
            EntityUid? act = null;
            if (_actions.AddAction(uid, ref act, id, uid, action))
                component.GrantedActions.Add(act.Value);
        }
    }
}
