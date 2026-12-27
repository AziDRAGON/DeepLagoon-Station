using Content.Server.Movement.Systems;
using Content.Server.Temperature.Components;
using Content.Server.Temperature.Systems;
using Content.Shared._Mono.PersonalShield;
using Content.Shared.Atmos;
using Content.Shared.Clothing;
using Content.Shared.Clothing.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Inventory;
using Content.Shared.Item.ItemToggle;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Systems;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using Content.Shared.Item;
using System.Linq;
using Robust.Server.GameObjects;
using Robust.Shared.Containers;

namespace Content.Server._DeepLagoon.Modsuits;

public sealed partial class ModSystem
{
    private const string StowedToolSlot = "mod-stowed-tool";
    private const string GeneralStorageFamily = "storage";

    [Dependency] private SharedStorageSystem _storage = default!;
    [Dependency] private SharedPointLightSystem _light = default!;
    [Dependency] private SharedMagbootsSystem _magboots = default!;
    [Dependency] private ItemToggleSystem _toggle = default!;
    [Dependency] private JetpackSystem _jetpack = default!;
    [Dependency] private MovementSpeedModifierSystem _speed = default!;
    [Dependency] private TemperatureSystem _temperature = default!;

    private void UseModule(Entity<ModControlComponent> suit, Entity<ModModuleComponent> module, EntityUid user)
    {
        var comp = module.Comp;

        if (comp.Active)
        {
            StopModule(module);
            return;
        }

        if (_timing.CurTime < comp.NextUse || !TryGetEffectTarget(suit, comp, user, out var target))
            return;

        if (comp.Mode == ModModuleMode.JumpJet)
        {
            StartJumpJet(suit, module, user);
            return;
        }

        if (!_power.HasCharge(suit, comp.UseCharge, user: user))
            return;

        var activated = comp.Mode switch
        {
            ModModuleMode.Tool => DeployTool(module, user),
            ModModuleMode.Dispense => Dispense(module, user),
            ModModuleMode.Flashlight => EnableLight(suit, comp),
            ModModuleMode.Magboots => EnableMagboots(target, user, comp),
            ModModuleMode.Jetpack => EnableJetpack(suit, user, comp),
            ModModuleMode.Cloak => EnableCloak(module, user),
            ModModuleMode.Toggle or ModModuleMode.ThermalRegulator => EnableEffects(target, comp, user),
            _ => false,
        };

        if (activated)
        {
            comp.NextUse = _timing.CurTime + comp.UseDelay;
            if (!_power.TryUseCharge(suit, comp.UseCharge))
                StopModule(module);
            else if (comp.Active)
                RefreshPinnedAction(comp);
        }
    }

    private bool TryGetEffectTarget(EntityUid suit, ModModuleComponent module, EntityUid user, out EntityUid target)
    {
        target = module.AffectsWearer ? user : suit;
        if (module.Mode == ModModuleMode.Cloak &&
            _deployment.GetAttachedToggleStatus(suit) != ToggleableClothingAttachedStatus.AllToggled)
            return false;

        if (module.Slot == null)
            return true;

        if (!_inventory.TryGetSlotEntity(user, module.Slot, out var equipped) ||
            !TryComp<Content.Shared.Clothing.Components.AttachedClothingComponent>(equipped, out var attached) ||
            attached.AttachedUid != suit)
            return false;

        if (TryComp<Content.Shared._Goobstation.Clothing.Components.SealableClothingComponent>(equipped, out var part) && !part.IsSealed)
            return false;
        target = module.AffectsWearer ? user : equipped.Value;
        return true;
    }

    private void OnModuleStorageInteract(Entity<ModModuleComponent> module, ref StorageInteractAttemptEvent args)
    {
        if (module.Comp.Mode == ModModuleMode.Storage && module.Comp.Host == null)
            args.Cancelled = true;
    }

    private void OnModuleStorageUiOpened(Entity<ModModuleComponent> module, ref BoundUIOpenedEvent args)
    {
        if (Equals(args.UiKey, StorageComponent.StorageUiKey.Key) &&
            (module.Comp.Host is not {} host || !CanUse(host, args.Actor)))
            _ui.CloseUi(module.Owner, StorageComponent.StorageUiKey.Key, args.Actor);
    }

    private void OnModuleStorageInsert(Entity<ModModuleComponent> module, ref ContainerIsInsertingAttemptEvent args)
    {
        if (module.Comp.Mode == ModModuleMode.Storage && module.Comp.Host == null &&
            args.Container.ID == StorageComponent.ContainerId)
            args.Cancel();

        if (args.Container.ID != StorageComponent.ContainerId || args.Container.Contains(args.EntityUid)) return;
        if (module.Comp.StorageMaxItems > 0 && !args.AssumeEmpty && args.Container.Count >= module.Comp.StorageMaxItems ||
            module.Comp.StorageMaxWeight > 0 && (args.AssumeEmpty ? 0 : args.Container.ContainedEntities.Sum(SourceStorageWeight)) + SourceStorageWeight(args.EntityUid) > module.Comp.StorageMaxWeight)
            args.Cancel();
    }

    private int SourceStorageWeight(EntityUid uid) => CompOrNull<ItemComponent>(uid)?.Size.Id switch
    {
        "Tiny" => 1, "Small" => 2, "Normal" => 3, "Large" => 4, "Huge" => 5, "Ginormous" => 6, _ => 6,
    };

    private void CloseModuleStorage(EntityUid suit)
    {
        if (!TryComp<ModControlComponent>(suit, out var control))
            return;

        foreach (var item in control.Modules.ContainedEntities)
        {
            if (HasComp<StorageComponent>(item))
                _ui.CloseUi(item, StorageComponent.StorageUiKey.Key);
        }
    }

    private void OpenModuleStorage(EntityUid module, EntityUid user)
    {
        _storage.OpenStorageUI(module, user, silent: false);
    }

    private void OnActivateStorage(EntityUid suit, ModControlComponent control, ActivateInWorldEvent args)
    {
        // Suits with built-in storage already handle activation through StorageSystem.
        if (!args.Handled && args.Complex && !HasComp<StorageComponent>(suit))
            args.Handled = TryToggleModuleStorage(suit, control, args.User);
    }

    private void OnOpenAttachedStorage(Entity<ModControlComponent> suit, ref OpenAttachedStorageEvent args)
    {
        if (IsWorn(suit, args.User))
            TryToggleModuleStorage(suit, suit.Comp, args.User);
    }

    private bool TryToggleModuleStorage(EntityUid suit, ModControlComponent control, EntityUid user)
    {
        if (!CanUse(suit, user))
            return false;

        EntityUid? storageModule = null;
        foreach (var item in control.Modules.ContainedEntities)
        {
            if (!TryComp<ModModuleComponent>(item, out var module) || module.Mode != ModModuleMode.Storage ||
                !TryComp<StorageComponent>(item, out var storage) || !storage.OpenOnActivate)
                continue;

            if (module.Family == GeneralStorageFamily)
            {
                storageModule = item;
                break;
            }

            storageModule ??= item;
        }

        if (storageModule is not { } target)
            return false;

        ToggleModuleStorage(target, user);
        return true;
    }

    private void ToggleModuleStorage(EntityUid target, EntityUid user)
    {
        if (_ui.IsUiOpen(target, StorageComponent.StorageUiKey.Key, user))
            _ui.CloseUi(target, StorageComponent.StorageUiKey.Key, user);
        else
            OpenModuleStorage(target, user);
    }

    private bool Dispense(Entity<ModModuleComponent> module, EntityUid user)
    {
        if (module.Comp.Dispense is not {} proto)
            return false;

        var item = Spawn(proto, Transform(user).Coordinates);
        _hands.TryPickupAnyHand(user, item);
        return true;
    }

    private bool DeployTool(Entity<ModModuleComponent> module, EntityUid user)
    {
        if (module.Comp.Tool is not {} proto)
            return false;

        var slot = _containers.EnsureContainer<ContainerSlot>(module, StowedToolSlot);
        var tool = module.Comp.DeployedTool ?? slot.ContainedEntity;
        if (tool == null || TerminatingOrDeleted(tool.Value))
        {
            tool = Spawn(proto, Transform(user).Coordinates);
            EnsureComp<ModLinkedToolComponent>(tool.Value).Module = module;
            module.Comp.DeployedTool = tool;
            if (!_containers.Insert(tool.Value, slot))
            {
                QueueDel(tool);
                return false;
            }
        }

        module.Comp.DeployedTool = tool;
        if (!_hands.TryPickupAnyHand(user, tool.Value))
        {
            Notify(module, user, "mod-free-hand");
            return false;
        }

        module.Comp.Active = true;
        return true;
    }

    private void OnToolInsertAttempt(Entity<ModLinkedToolComponent> tool, ref ContainerGettingInsertedAttemptEvent args)
    {
        var moduleUid = tool.Comp.Module;
        if (args.Container.Owner == moduleUid && args.Container.ID == StowedToolSlot)
            return;

        if (!TryComp<ModModuleComponent>(moduleUid, out var module) ||
            module.Host is not {} host || !IsWorn(host, args.Container.Owner) ||
            !_hands.TryGetHand(args.Container.Owner, args.Container.ID, out _))
            args.Cancel();
    }

    private bool EnableLight(EntityUid suit, ModModuleComponent module)
    {
        if (!TryComp<PointLightComponent>(suit, out var light))
            return false;

        _light.SetEnabled(suit, true, light);
        module.Active = true;
        return true;
    }

    private bool EnableMagboots(EntityUid boots, EntityUid user, ModModuleComponent module)
    {
        if (!HasComp<MagbootsComponent>(boots) || !_toggle.TryActivate(boots, user, predicted: false))
            return false;

        module.EffectTarget = boots;
        module.Active = true;
        return true;
    }

    private bool EnableJetpack(EntityUid suit, EntityUid user, ModModuleComponent module)
    {
        if (_jetpack.IsUserFlying(user) || HasComp<JetpackComponent>(suit))
            return false;

        EnsureComp<ModPoweredJetpackComponent>(suit);
        var jetpack = AddComp<JetpackComponent>(suit);
        _jetpack.SetEnabled(suit, jetpack, true, user);
        module.Active = HasComp<ActiveJetpackComponent>(suit);
        if (!module.Active)
        {
            RemComp<JetpackComponent>(suit);
            RemComp<ModPoweredJetpackComponent>(suit);
        }

        return module.Active;
    }

    private bool EnableEffects(EntityUid target, ModModuleComponent module, EntityUid user)
    {
        if (module.Active)
            return true;

        foreach (var (name, entry) in module.Effects)
        {
            var type = entry.Component.GetType();
            if (EntityManager.HasComponent(target, type))
                continue;

            EntityManager.AddComponents(target, new Robust.Shared.Prototypes.ComponentRegistry { [name] = entry }, removeExisting: false);
            if (EntityManager.TryGetComponent(target, type, out var applied))
            {
                module.AppliedEffects.Add(applied);
                BindSourceEffect(applied, module.Host);
            }
        }

        module.EffectTarget = target;
        module.Active = true;
        _speed.RefreshMovementSpeedModifiers(user, alsoFriction: true);
        return true;
    }

    private void StopModule(Entity<ModModuleComponent> module, bool revealCloak = true)
    {
        var comp = module.Comp;
        if (!comp.Active)
            return;

        comp.Active = false;
        RefreshPinnedAction(comp);

        var host = comp.Host;
        var target = comp.EffectTarget;
        comp.EffectTarget = null;
        var wearer = TryComp<ModLinkComponent>(host, out var link) ? link.Wearer : null;

        if (comp.Mode == ModModuleMode.Tool && comp.DeployedTool is {} tool && !TerminatingOrDeleted(tool))
        {
            if (TerminatingOrDeleted(module) ||
                !_containers.Insert(tool, _containers.EnsureContainer<ContainerSlot>(module, StowedToolSlot)))
                QueueDel(tool);
        }

        if (comp.Mode == ModModuleMode.Flashlight && host is {} controller && TryComp<PointLightComponent>(controller, out var light))
            _light.SetEnabled(controller, false, light);

        if (comp.Mode == ModModuleMode.Jetpack && host is {} jetpackUid &&
            TryComp<JetpackComponent>(jetpackUid, out var jetpack) && HasComp<ModPoweredJetpackComponent>(jetpackUid))
        {
            if (jetpack.JetpackUser is {} user)
                _jetpack.SetEnabled(jetpackUid, jetpack, false, user);
            RemComp<JetpackComponent>(jetpackUid);
            RemComp<ModPoweredJetpackComponent>(jetpackUid);
        }

        if (comp.Mode == ModModuleMode.Cloak && target is {} cloaked)
        {
            RemComp<ModCloakedComponent>(cloaked);
            if (revealCloak && !TerminatingOrDeleted(cloaked))
                RevealCloak(cloaked, comp);
        }

        if (target is {} attached && !TerminatingOrDeleted(attached))
        {
            if (comp.Mode == ModModuleMode.Magboots)
                _toggle.TryDeactivate(attached, wearer, predicted: false);

            foreach (var effect in comp.AppliedEffects)
            {
                if (!EntityManager.TryGetComponent(attached, effect.GetType(), out var current) || !ReferenceEquals(effect, current))
                    continue;

                // Removing the temporary field must not reset its fracture cooldown.
                if (effect is PersonalShieldComponent shield && shield.Runtime.Offline > 0)
                {
                    var ready = _timing.CurTime + TimeSpan.FromSeconds(shield.Runtime.Offline);
                    if (ready > comp.NextUse)
                        comp.NextUse = ready;
                }

                EntityManager.RemoveComponent(attached, effect);
            }
        }

        comp.AppliedEffects.Clear();
        if (wearer is {} wearerUid)
            _speed.RefreshMovementSpeedModifiers(wearerUid, alsoFriction: true);
    }

    private void StopModules(Entity<ModControlComponent> suit)
    {
        foreach (var uid in suit.Comp.Modules.ContainedEntities)
        {
            if (TryComp<ModModuleComponent>(uid, out var module))
                StopModule((uid, module));
        }
    }

    private void UpdateModules(Entity<ModControlComponent> suit, EntityUid user)
    {
        if (!IsWorn(suit, user) || _mobState.IsDead(user) || !IsSealed(suit) || !HasCore(suit) ||
            !_power.HasCharge(suit, 0.01f))
        {
            StopModules(suit);
            return;
        }

        foreach (var uid in suit.Comp.Modules.ContainedEntities)
        {
            if (!TryComp<ModModuleComponent>(uid, out var module))
                continue;

            var draw = module.Active && module.Mode != ModModuleMode.Passive ? module.ActiveCharge : module.IdleCharge;
            if (draw > 0 && !_power.TryUseCharge(suit, draw * TickInterval))
            {
                StopModules(suit);
                return;
            }

            if (!TryGetEffectTarget(suit, module, user, out var target) ||
                module.Active && module.Mode != ModModuleMode.Cloak && module.EffectTarget != null && module.EffectTarget != target ||
                module.Active && module.Mode == ModModuleMode.Tool && !_hands.IsHolding(user, module.DeployedTool) ||
                module.Active && module.Mode == ModModuleMode.Jetpack && !HasComp<ActiveJetpackComponent>(suit) ||
                module.Active && module.Mode == ModModuleMode.Magboots && !_toggle.IsActivated(target) ||
                module.Active && module.AppliedEffects.Any(effect =>
                    effect is PersonalShieldComponent { Activated: false, Runtime.Shatter: <= 0 }))
            {
                StopModule((uid, module));
                continue;
            }

            if (!module.Active && module.Mode != ModModuleMode.Passive)
                continue;

            if (!module.Active)
                EnableEffects(target, module, user);

            if (module.Mode == ModModuleMode.ThermalRegulator && TryComp<TemperatureComponent>(user, out var temperature))
            {
                var difference = Atmospherics.T0C + module.TargetTemperature - temperature.CurrentTemperature;
                var adjustment = Math.Clamp(difference * 0.1f, -0.5f, 0.5f);
                if (MathF.Abs(adjustment) > 0.01f)
                    _temperature.ForceChangeTemperature(user, temperature.CurrentTemperature + adjustment, temperature);
            }
        }
    }
}
