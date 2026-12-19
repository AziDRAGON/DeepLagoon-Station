using Content.Client.Rendering;
using System.Linq;
using System.Numerics;
using Content.Client.Animations;
using Content.Client.Gameplay;
using Content.Client.Items;
using Content.Client.Projectiles;
using Content.Client.Weapons.Ranged.Components;
using Content.Shared.Camera;
using Content.Shared.CombatMode;
using Content.Shared.Damage;
using Content.Shared.Hands.Components;
using Content.Shared._Mono.FireControl;
using Content.Shared._RMC14.Weapons.Ranged.Prediction;
using Content.Shared.Mech.Components;
using Content.Shared.Projectiles;
using Content.Shared.Weapons.Hitscan.Components;
using Content.Shared.Weapons.Ranged;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Events;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Client.Animations;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.Input;
using Robust.Client.Player;
using Robust.Client.State;
using Robust.Shared.Animations;
using Robust.Shared.Audio;
using Robust.Shared.Input;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;
using SharedGunSystem = Content.Shared.Weapons.Ranged.Systems.SharedGunSystem;
using TimedDespawnComponent = Robust.Shared.Spawners.TimedDespawnComponent;

namespace Content.Client.Weapons.Ranged.Systems;

public sealed partial class GunSystem : SharedGunSystem
{
    [Dependency] private TransformSystem _renderTransform = default!;
    [Dependency] private IEyeManager _eyeManager = default!;
    [Dependency] private IInputManager _inputManager = default!;
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private IStateManager _state = default!;
    [Dependency] private AnimationPlayerSystem _animPlayer = default!;
    [Dependency] private InputSystem _inputSystem = default!;
    [Dependency] private SharedCameraRecoilSystem _recoil = default!;
    private SharedMapSystem _maps => Robust.Shared.IoC.IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>().System<SharedMapSystem>();
    [Dependency] private SharedTransformSystem _xform = default!;
    [Dependency] private SpriteSystem _sprite = default!;
    [Dependency] private Robust.Client.Physics.PhysicsSystem _physics = default!;

    public static readonly EntProtoId HitscanProto = "HitscanEffect";
    public static readonly EntProtoId HitscanRootProto = "HitscanEffectRoot";

    public bool SpreadOverlay
    {
        get => _spreadOverlay;
        set
        {
            if (_spreadOverlay == value)
                return;

            _spreadOverlay = value;
            var overlayManager = IoCManager.Resolve<IOverlayManager>();

            if (_spreadOverlay)
            {
                overlayManager.AddOverlay(new GunSpreadOverlay(
                    EntityManager,
                    _eyeManager,
                    Timing,
                    _inputManager,
                    _player,
                    this,
                    EntityManager.System<TransformSystem>()));
            }
            else
            {
                overlayManager.RemoveOverlay<GunSpreadOverlay>();
            }
        }
    }

    private bool _spreadOverlay;

    public override void Initialize()
    {
        base.Initialize();
        UpdatesOutsidePrediction = true;
        SubscribeLocalEvent<AmmoCounterComponent, ItemStatusCollectMessage>(OnAmmoCounterCollect);
        SubscribeLocalEvent<AmmoCounterComponent, UpdateClientAmmoEvent>(OnUpdateClientAmmo);
        SubscribeAllEvent<MuzzleFlashEvent>(OnMuzzleFlash);

        // Plays animated effects on the client.
        SubscribeNetworkEvent<HitscanEvent>(OnHitscan);

        InitializeMagazineVisuals();
        InitializeSpentAmmo();
    }

    private void OnUpdateClientAmmo(EntityUid uid, AmmoCounterComponent ammoComp, ref UpdateClientAmmoEvent args)
    {
        UpdateAmmoCount(uid, ammoComp);
    }

    private void OnMuzzleFlash(MuzzleFlashEvent args)
    {
        var gunUid = GetEntity(args.Uid);

        // Find the gun's holder by checking its parent entity
        // If the gun is being held, its parent will be a hand container, and the hand container's parent will be the holder
        EntityUid? holder = null;

        if (TryComp(gunUid, out TransformComponent? gunXform) && gunXform.ParentUid != EntityUid.Invalid)
        {
            var parent = gunXform.ParentUid;
            // Check if the parent has HandsComponent (it's the holder)
            if (HasComp<HandsComponent>(parent))
            {
                holder = parent;
            }
            else
            {
                // The parent might be a hand container, check its parent
                var parentXform = Transform(parent);
                if (parentXform.ParentUid != EntityUid.Invalid && HasComp<HandsComponent>(parentXform.ParentUid))
                {
                    holder = parentXform.ParentUid;
                }
            }
        }

        CreateEffect(gunUid, args, holder);
    }



    private void OnHitscan(HitscanEvent ev)
    {
        if (!float.IsFinite(ev.Distance) || ev.Distance <= 0f)
            return;

        var origin = GetCoordinates(ev.Origin);

        if (!HasComp<TransformComponent>(origin.EntityId))
            return;

        // Создаём луч в исходной точке выстрела,
        // не привязывая его к движению стрелка.
        var root = SpawnAttachedTo(
            HitscanRootProto,
            origin,
            rotation: ev.ShotAngle);

        // Вспышка у ствола.
        if (ev.MuzzleFlash != null && ev.Distance >= 1f)
        {
            SpawnHitscanPart(
                root,
                0.5f,
                ev.MuzzleFlash,
                1f);
        }

        // Основная линия лазера.
        if (ev.TravelFlash != null && ev.Distance > 1.5f)
        {
            SpawnHitscanPart(
                root,
                (ev.Distance + 0.5f) / 2f,
                ev.TravelFlash,
                ev.Distance - 1.5f);
        }

        // Место попадания.
        if (ev.ImpactFlash != null)
        {
            SpawnHitscanPart(
                root,
                ev.Distance,
                ev.ImpactFlash,
                1f);
        }

        // Сбрасываем интерполяцию отображения
        // у всего лазера и его дочерних частей.
        EntityManager.CancelVisualInterpolation(root);
    }

    private void SpawnHitscanPart(
        EntityUid root,
        float localOffset,
        SpriteSpecifier spriteSpecifier,
        float scale,
        Angle? localRotation = null)
    {
        if (spriteSpecifier is not SpriteSpecifier.Rsi rsi)
            return;

        var coords = new EntityCoordinates(
            root,
            new Vector2(localOffset, 0f));

        // Создаём часть луча сразу с нужным
        // локальным поворотом.
        var ent = SpawnAttachedTo(
            HitscanProto,
            coords,
            rotation: localRotation ?? Angle.Zero);

        var sprite = Comp<SpriteComponent>(ent);

        sprite[EffectLayers.Unshaded].AutoAnimated = false;
        sprite.LayerSetSprite(EffectLayers.Unshaded, rsi);
        sprite.LayerSetState(EffectLayers.Unshaded, rsi.RsiState);
        sprite.Scale = new Vector2(scale, 1f);
        sprite[EffectLayers.Unshaded].Visible = true;

        // Возвращаем исходную анимацию на 0.48 секунды.
        var anim = new Animation()
        {
            Length = TimeSpan.FromSeconds(0.48f),
            AnimationTracks =
        {
            new AnimationTrackSpriteFlick()
            {
                LayerKey = EffectLayers.Unshaded,
                KeyFrames =
                {
                    new AnimationTrackSpriteFlick.KeyFrame(
                        rsi.RsiState,
                        0f),
                }
            }
        }
        };

        _animPlayer.Play(ent, anim, "hitscan-effect");
    }


    private static void SetupHitscanLayer(
        SpriteComponent sprite,
        EffectLayers layer,
        SpriteSpecifier? specifier,
        float offset,
        float scale,
        Angle rotation = default)
    {
        if (specifier is not SpriteSpecifier.Rsi rsi)
            return;

        // Устанавливаем спрайт слоя.
        sprite.LayerSetSprite(layer, rsi);
        sprite.LayerSetState(layer, rsi.RsiState);

        // Смещаем слой относительно единого начала луча.
        sprite.LayerSetOffset(
            layer,
            new Vector2(offset, 0f));

        // Масштабируем только этот слой.
        sprite.LayerSetScale(
            layer,
            new Vector2(scale, 1f));

        // Поворот относительно основного направления.
        sprite.LayerSetRotation(layer, rotation);

        // Анимация и видимость слоя.
        sprite[layer].AutoAnimated = true;
        sprite[layer].Visible = true;
    }


    public override void Update(float frameTime)
    {
        if (!Timing.IsFirstTimePredicted)
            return;

        var entityNull = _player.LocalEntity;

        if (entityNull == null || !TryComp<CombatModeComponent>(entityNull, out var combat) || !combat.IsInCombatMode)
        {
            return;
        }

        var entity = entityNull.Value;

        if (TryComp<MechPilotComponent>(entity, out var mechPilot)) // Goobstation
            entity = mechPilot.Mech;

        if (!TryGetGun(entity, out var gunUid))
        {
            return;
        }

        var useKey = gunUid.Comp.UseKey ? EngineKeyFunctions.Use : EngineKeyFunctions.UseSecondary;

        if (_inputSystem.CmdStates.GetState(useKey) != BoundKeyState.Down && !gunUid.Comp.BurstActivated)
        {
            if (gunUid.Comp.ShotCounter != 0)
                RaisePredictiveEvent(new RequestStopShootEvent { Gun = GetNetEntity(gunUid) });
            return;
        }

        if (gunUid.Comp.NextFire > Timing.CurTime)
            return;

        var mousePos = _eyeManager.PixelToMap(_inputManager.MouseScreenPosition);

        if (mousePos.MapId == MapId.Nullspace)
        {
            if (gunUid.Comp.ShotCounter != 0)
                RaisePredictiveEvent(new RequestStopShootEvent { Gun = GetNetEntity(gunUid) });

            return;
        }


        // On high-speed grids the eye's map position and the interpolated
        // character transform may be updated on different frames. PixelToMap
        // uses the eye; take the aim offset in that same frame, then apply it
        // to the actor's simulation position for the networked shot.
        var simulatedShooter = TransformSystem.GetMapCoordinates(entity);
        var renderedShooter = _renderTransform.GetMapCoordinates(Transform(entity));
        var eyePosition = _eyeManager.CurrentEye.Position;
        var aimOrigin = renderedShooter;

        // Only use the camera as an origin while it is following this actor.
        // Remote cameras and vehicle-mounted viewports should not be redirected.
        if (eyePosition.MapId == mousePos.MapId &&
            renderedShooter.MapId == mousePos.MapId &&
            Vector2.DistanceSquared(eyePosition.Position, renderedShooter.Position) < 36f)
        {
            aimOrigin = eyePosition;
        }

        var coordinates = TransformSystem.ToCoordinates(entity, new MapCoordinates(
            simulatedShooter.Position + mousePos.Position - aimOrigin.Position,
            mousePos.MapId));

        NetEntity? target = null;
        if (_state.CurrentState is GameplayStateBase screen)
            target = GetNetEntity(screen.GetDamageableClickedEntity(mousePos)); // Goob edit

        Log.Debug($"Sending shoot request tick {Timing.CurTick} / {Timing.CurTime}");

        if (_player.LocalSession is not { } session)
            return;

        var projectiles = ShootRequested(GetNetEntity(gunUid), GetNetCoordinates(coordinates), target, null, (Robust.Shared.Player.ICommonSession)session);

        RaisePredictiveEvent(new RequestShootEvent()
        {
            Target = target,
            Coordinates = GetNetCoordinates(coordinates),
            Gun = GetNetEntity(gunUid),
            Shot = projectiles?.Select(e => e.Entity.Id).ToList(),
        });
    }

    public override void Shoot(EntityUid gunUid, GunComponent gun, List<(EntityUid? Entity, IShootable Shootable)> ammo,
        EntityCoordinates fromCoordinates, EntityCoordinates toCoordinates, out bool userImpulse, EntityUid? user = null, bool throwItems = false)
    {
        userImpulse = true;

        // Rather than splitting client / server for every ammo provider it's easier
        // to just delete the spawned entities. This is for programmer sanity despite the wasted perf.
        // This also means any ammo specific stuff can be grabbed as necessary.
        var direction = TransformSystem.ToMapCoordinates(fromCoordinates).Position - TransformSystem.ToMapCoordinates(toCoordinates).Position;
        var worldAngle = direction.ToAngle().Opposite();

        foreach (var (ent, shootable) in ammo)
        {
            if (throwItems)
            {
                Recoil(user, direction, gun.CameraRecoilScalarModified);
                if (IsClientSide(ent!.Value))
                    Del(ent.Value);
                else
                    RemoveShootable(ent.Value);
                continue;
            }

            switch (shootable)
            {
                case CartridgeAmmoComponent cartridge:
                    if (!cartridge.Spent)
                    {
                        SetCartridgeSpent(ent!.Value, cartridge, true);
                        MuzzleFlash(gunUid, cartridge, worldAngle, user);
                        Audio.PlayPredicted(cartridge.SoundGunshot ?? gun.SoundGunshotModified, gunUid, user);
                        Recoil(user, direction, gun.CameraRecoilScalarModified);
                        // TODO: Can't predict entity deletions.
                        //if (cartridge.DeleteOnSpawn)
                        //    Del(cartridge.Owner);
                    }
                    else
                    {
                        userImpulse = false;
                        Audio.PlayPredicted(gun.SoundEmpty, gunUid, user);
                    }

                    if (IsClientSide(ent!.Value))
                        Del(ent.Value);

                    break;
                case AmmoComponent newAmmo:
                    MuzzleFlash(gunUid, newAmmo, worldAngle, user);
                    Audio.PlayPredicted(gun.SoundGunshotModified, gunUid, user);
                    Recoil(user, direction, gun.CameraRecoilScalarModified);
                    if (IsClientSide(ent!.Value))
                        Del(ent.Value);
                    else
                        RemoveShootable(ent.Value);
                    break;
                case HitscanAmmoComponent:
                    Audio.PlayPredicted(gun.SoundGunshotModified, gunUid, user);
                    Recoil(user, direction, gun.CameraRecoilScalarModified);
                    break;
            }
        }
    }

    private void Recoil(EntityUid? user, Vector2 recoil, float recoilScalar)
    {
        if (!Timing.IsFirstTimePredicted || user == null || recoil == Vector2.Zero || recoilScalar == 0)
            return;

        _recoil.KickCamera(user.Value, recoil.Normalized() * 0.5f * recoilScalar);
    }

    protected override void Popup(string message, EntityUid? uid, EntityUid? user)
    {
        if (uid == null || user == null || !Timing.IsFirstTimePredicted)
            return;

        PopupSystem.PopupEntity(message, uid.Value, user.Value);
    }

    protected override void CreateEffect(EntityUid gunUid, MuzzleFlashEvent message, EntityUid? user = null)
    {
        if (!Timing.IsFirstTimePredicted)
            return;

        // EntityUid check added to stop throwing exceptions due to https://github.com/space-wizards/space-station-14/issues/28252
        // TODO: Check to see why invalid entities are firing effects.
        if (gunUid == EntityUid.Invalid)
        {
            Log.Debug($"Invalid Entity sent MuzzleFlashEvent (proto: {message.Prototype}, gun: {ToPrettyString(gunUid)})");
            return;
        }

        var gunXform = Transform(gunUid);
        var gridUid = gunXform.GridUid;
        EntityCoordinates coordinates;

        if (TryComp(gridUid, out MapGridComponent? mapGrid))
        {
            coordinates = new EntityCoordinates(gridUid.Value, _maps.LocalToGrid(gridUid.Value, mapGrid, gunXform.Coordinates));
        }
        else if (gunXform.MapUid != null)
        {
            coordinates = new EntityCoordinates(gunXform.MapUid.Value, TransformSystem.GetWorldPosition(gunXform));
        }
        else
        {
            return;
        }

        var ent = Spawn(message.Prototype, coordinates);
        TransformSystem.SetWorldRotationNoLerp(ent, message.Angle);

        // Don't track muzzle flash to user if this is a fire control console weapon (ship artillery)
        // Note: FireControllableComponent is server-only, so we can't check it on client
        // The server will handle this check
        if (user != null)
        {
            var track = EnsureComp<TrackUserComponent>(ent);
            track.User = user;
            track.Offset = Vector2.UnitX / 2f;
        }

        var lifetime = 0.4f;

        if (TryComp<TimedDespawnComponent>(gunUid, out var despawn))
        {
            lifetime = despawn.Lifetime;
        }

        var anim = new Animation()
        {
            Length = TimeSpan.FromSeconds(lifetime),
            AnimationTracks =
            {
                new AnimationTrackComponentProperty
                {
                    ComponentType = typeof(SpriteComponent),
                    Property = nameof(SpriteComponent.Color),
                    InterpolationMode = AnimationInterpolationMode.Linear,
                    KeyFrames =
                    {
                        new AnimationTrackProperty.KeyFrame(Color.White.WithAlpha(1f), 0),
                        new AnimationTrackProperty.KeyFrame(Color.White.WithAlpha(0f), lifetime)
                    }
                }
            }
        };

        _animPlayer.Play(ent, anim, "muzzle-flash");
        if (!TryComp(gunUid, out PointLightComponent? light))
        {
            light = Factory.GetComponent<PointLightComponent>();
            light.NetSyncEnabled = false;
            AddComp(gunUid, light);
        }

        Lights.SetEnabled(gunUid, true, light);
        Lights.SetRadius(gunUid, 2f, light);
        Lights.SetColor(gunUid, Color.FromHex("#cc8e2b"), light);
        Lights.SetEnergy(gunUid, 5f, light);

        var animTwo = new Animation()
        {
            Length = TimeSpan.FromSeconds(lifetime),
            AnimationTracks =
            {
                new AnimationTrackComponentProperty
                {
                    ComponentType = typeof(PointLightComponent),
                    Property = nameof(PointLightComponent.Energy),
                    InterpolationMode = AnimationInterpolationMode.Linear,
                    KeyFrames =
                    {
                        new AnimationTrackProperty.KeyFrame(5f, 0),
                        new AnimationTrackProperty.KeyFrame(0f, lifetime)
                    }
                },
                new AnimationTrackComponentProperty
                {
                    ComponentType = typeof(PointLightComponent),
                    Property = nameof(PointLightComponent.AnimatedEnable),
                    InterpolationMode = AnimationInterpolationMode.Linear,
                    KeyFrames =
                    {
                        new AnimationTrackProperty.KeyFrame(true, 0),
                        new AnimationTrackProperty.KeyFrame(false, lifetime)
                    }
                }
            }
        };

        var uidPlayer = EnsureComp<AnimationPlayerComponent>(gunUid);

        _animPlayer.Stop(gunUid, uidPlayer, "muzzle-flash-light");
        _animPlayer.Play((gunUid, uidPlayer), animTwo, "muzzle-flash-light");
    }

    // TODO: Move RangedDamageSoundComponent to shared so this can be predicted.
    public override void PlayImpactSound(
        EntityUid otherEntity,
        DamageSpecifier? modifiedDamage,
        SoundSpecifier? weaponSound,
        bool forceWeaponSound,
        Robust.Shared.Player.Filter? filter = null,
        Entity<ProjectileComponent, PhysicsComponent>? projectile = null)
    {
    }

    public override void ShootProjectile(EntityUid uid,
        Vector2 direction,
        Vector2 gunVelocity,
        EntityUid gunUid,
        EntityUid? user = null,
        float speed = 20f,
        float offset = 0f) // Mono
    {
        EnsureComp<PredictedProjectileClientComponent>(uid);
        _physics.UpdateIsPredicted(uid);
        base.ShootProjectile(uid, direction, gunVelocity, gunUid, user, speed, offset);
    }
}
