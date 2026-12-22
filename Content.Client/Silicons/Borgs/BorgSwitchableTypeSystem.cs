using Content.Shared.Movement.Components;
using Content.Shared.Silicons.Borgs;
using Content.Shared.Silicons.Borgs.Components;
using Robust.Client.GameObjects;
using Robust.Client.ResourceManagement;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.TypeSerializers.Implementations;
using Content.Client._Arcane.SiliconStanding;
using Content.Shared._Arcane.SiliconStanding;

namespace Content.Client.Silicons.Borgs;

/// <summary>
/// Client side logic for borg type switching. Sets up primarily client-side visual information.
/// </summary>
/// <seealso cref="SharedBorgSwitchableTypeSystem"/>
/// <seealso cref="BorgSwitchableTypeComponent"/>
public sealed partial class BorgSwitchableTypeSystem : SharedBorgSwitchableTypeSystem
{
    [Dependency] private SiliconRestingVisualizerSystem _restingVisualizer = default!;
    [Dependency] private BorgSystem _borgSystem = default!;
    [Dependency] private AppearanceSystem _appearance = default!;
    [Dependency] private IPrototypeManager _prototypeManager = default!;
    [Dependency] private IResourceCache _resourceCache = default!;
    [Dependency] private SpriteSystem _sprite = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<BorgSwitchableTypeComponent, AfterAutoHandleStateEvent>(AfterStateHandler);
        SubscribeLocalEvent<BorgSwitchableTypeComponent, ComponentStartup>(OnComponentStartup);
    }

    private void OnComponentStartup(Entity<BorgSwitchableTypeComponent> ent, ref ComponentStartup args)
    {
        UpdateEntityAppearance(ent);
    }

    private void AfterStateHandler(Entity<BorgSwitchableTypeComponent> ent, ref AfterAutoHandleStateEvent args)
    {
        UpdateEntityAppearance(ent);
    }

    protected override void UpdateEntityAppearance(
        Entity<BorgSwitchableTypeComponent> entity,
        BorgTypePrototype prototype,
        BorgSubtypePrototype subtypePrototype)
    {
        var bodyState = subtypePrototype.BodyState ?? prototype.SpriteBodyState;
        var hasMindState = subtypePrototype.HasMindState ?? prototype.SpriteHasMindState;
        var noMindState = subtypePrototype.NoMindState ?? prototype.SpriteNoMindState;
        var toggleLightState = subtypePrototype.ToggleLightState ?? prototype.SpriteToggleLightState;

        TryComp(entity, out SpriteComponent? sprite);
        if (sprite != null)
        {
            var rsiPath = SpriteSpecifierSerializer.TextureRoot / subtypePrototype.SpritePath;
            if (_resourceCache.TryGetResource<RSIResource>(rsiPath, out var resource))
            {
                _sprite.LayerSetRsi((entity, sprite), BorgVisualLayers.Body, resource.RSI, bodyState);
                _sprite.LayerSetRsi((entity, sprite), BorgVisualLayers.Light, resource.RSI, subtypePrototype.NoMindState ?? bodyState);
                _sprite.LayerSetRsi((entity, sprite), BorgVisualLayers.LightStatus, resource.RSI, toggleLightState);
            }
            _sprite.LayerSetRsiState((entity, sprite), BorgVisualLayers.Body, bodyState);
            _sprite.LayerSetRsiState((entity, sprite), BorgVisualLayers.LightStatus, bodyState);
            _sprite.LayerSetRsiState((entity, sprite), BorgVisualLayers.LightStatus, toggleLightState);
        }

        if (TryComp(entity, out BorgChassisComponent? chassis))
        {
            _borgSystem.SetMindStates(
                (entity.Owner, chassis),
                hasMindState,
                noMindState);

            if (TryComp(entity, out AppearanceComponent? appearance))
            {
                // Queue update so state changes apply.
                _appearance.QueueUpdate(entity, appearance);
            }
        }

        var movementState = subtypePrototype.BodyMovementState ?? prototype.SpriteBodyMovementState;
        if (!subtypePrototype.DisableMovementVisuals && movementState is { } bodyMovementState)
        {
            var spriteMovement = EnsureComp<SpriteMovementComponent>(entity);
            spriteMovement.NoMovementLayers.Clear();
            spriteMovement.MovementLayers.Clear();

            spriteMovement.NoMovementLayers["movement"] = new PrototypeLayerData
            {
                State = bodyState,
            };
            spriteMovement.MovementLayers["movement"] = new PrototypeLayerData
            {
                State = bodyMovementState,
            };

            // Imported borg RSIs can carry animated mind/flashlight overlays too.
            var mindMovementState = subtypePrototype.HasMindMovementState
                                    ?? subtypePrototype.NoMindMovementState;
            if (mindMovementState is not null)
            {
                spriteMovement.NoMovementLayers["movement_light"] = new PrototypeLayerData
                {
                    State = hasMindState,
                };
                spriteMovement.MovementLayers["movement_light"] = new PrototypeLayerData
                {
                    State = mindMovementState,
                };
            }

            if (subtypePrototype.ToggleLightMovementState is { } lightMovementState)
            {
                spriteMovement.NoMovementLayers["movement_lightstatus"] = new PrototypeLayerData
                {
                    State = toggleLightState,
                };
                spriteMovement.MovementLayers["movement_lightstatus"] = new PrototypeLayerData
                {
                    State = lightMovementState,
                };
            }

            // Apply the current movement state immediately if the subtype was switched mid-move.
            var activeLayers = spriteMovement.IsMoving
                ? spriteMovement.MovementLayers
                : spriteMovement.NoMovementLayers;
            foreach (var (layer, data) in activeLayers)
            {
                _sprite.LayerSetData((entity.Owner, sprite), layer, data);
            }
        }
        else
        {
            RemComp<SpriteMovementComponent>(entity);
        }

        base.UpdateEntityAppearance(entity, prototype, subtypePrototype);
        if (HasComp<SiliconRestingComponent>(entity.Owner))
        {
            _restingVisualizer.Refresh(
                entity.Owner,
                overrideResting: true);
        }
    }
}
