using System.Numerics;
using System.Linq;
using Content.Server._DeepLagoon.SpaceEnvironment;
using Content.Server._Mono.Projectiles.TargetGuided;
using Content.Server._Mono.Projectiles.TargetSeeking;
using Content.Shared._Mono.Radar;
using Content.Shared.Mech.Components;
using Content.Shared.Projectiles;
using Content.Shared.Shuttles.Components;
using Robust.Shared.Map;
using Robust.Server.Player;
using Robust.Shared.Enums;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Network;

namespace Content.Server._Mono.Radar;

public sealed partial class RadarBlipSystem : EntitySystem
{
    [Dependency] private SharedTransformSystem _xform = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private OrbitalDebrisSystem _debris = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IPlayerManager _players = default!;
    [Dependency] private IServerNetManager _net = default!;
    private int _nextInterferenceColor;
    private static readonly Color[] InterferenceColors =
    [
        Color.FromHex("#FF707E"), Color.FromHex("#FFAB55"), Color.FromHex("#658BFF"),
        Color.FromHex("#B7A6FF"), Color.FromHex("#75DF83"), Color.FromHex("#59DAED"),
        Color.FromHex("#E984E3"), Color.FromHex("#F5DF64"),
    ];
    private readonly Dictionary<(ICommonSession Session, EntityUid Radar), TimeSpan> _nextRequest = new();
    private static readonly BlipConfig DebrisContact = new()
    {
        Bounds = new Box2(-3f, -3f, 3f, 3f),
        Color = Color.Orange,
        Shape = RadarBlipShape.Diamond,
    };

    // Pooled collections to avoid per-request heap churn
    private readonly List<BlipNetData> _tempBlipsCache = new();
    private readonly List<MissileVectorNetData> _tempMissileCache = new();
    private readonly List<HitscanNetData> _tempHitscansCache = new();
    private readonly List<EntityUid> _tempSourcesCache = new();
    private readonly List<Vector2> _tempSourcePositions = new();
    private readonly Dictionary<EntityUid, (Matrix3x2 Inverse, Angle Rotation)> _reportGridPoses = new();
    private readonly List<BlipConfig> _tempPaletteCache = new();
    private readonly Dictionary<BlipConfig, ushort> _paletteIndex = new();

    public override void Initialize()
    {
        base.Initialize();
        InitializeBlipIndex();
        SubscribeNetworkEvent<RequestBlipsEvent>(OnBlipsRequested);
        _net.RegisterNetMessage<MsgRadarPoll>(message =>
        {
            if (_players.TryGetSessionByChannel(message.MsgChannel, out var session))
                SendReport(message.Radar, session, telemetry: true);
        });
        _net.RegisterNetMessage<MsgRadarSnapshot>();
        SubscribeLocalEvent<RadarBlipComponent, ComponentShutdown>(OnBlipShutdown);
        SubscribeLocalEvent<RadarInterferenceComponent, ComponentStartup>(OnInterferenceStartup);
        _players.PlayerStatusChanged += OnPlayerStatusChanged;
    }

    private void OnInterferenceStartup(Entity<RadarInterferenceComponent> entity, ref ComponentStartup args)
    {
        if (entity.Comp.Color != null)
            return;

        entity.Comp.Color = InterferenceColors[_nextInterferenceColor];
        _nextInterferenceColor = (_nextInterferenceColor + 1) % InterferenceColors.Length;
    }

    public override void Shutdown()
    {
        _players.PlayerStatusChanged -= OnPlayerStatusChanged;
        _nextRequest.Clear();
        _blipsByMap.Clear();
        _blipMaps.Clear();
        base.Shutdown();
    }

    private void OnPlayerStatusChanged(object? sender, SessionStatusEventArgs args)
    {
        if (args.NewStatus == SessionStatus.InGame) return;
        foreach (var key in _nextRequest.Keys.Where(k => k.Session == args.Session).ToArray()) _nextRequest.Remove(key);
    }

    private void OnBlipsRequested(RequestBlipsEvent ev, EntitySessionEventArgs args)
        => SendReport(ev.Radar, args.SenderSession, telemetry: false);

    private void SendReport(NetEntity radarEntity, ICommonSession session, bool telemetry)
    {
        if (!TryGetEntity(radarEntity, out var radarUid) || radarUid is not { } console) return;
        var requestKey = (session, console);
        // Reject repeats for this console, without suppressing another authorized open radar.
        if (_nextRequest.TryGetValue(requestKey, out var next) && _timing.CurTime < next) return;
        if (!TryComp<RadarConsoleComponent>(radarUid, out var radar)
            || session.Status != SessionStatus.InGame
            || session.AttachedEntity is not { } actor
            || !TryComp<UserInterfaceUserComponent>(actor, out var uiUser)
            || !uiUser.OpenInterfaces.TryGetValue(radarUid.Value, out var openKeys)
        )
            return;

        // Contacts must not turn arbitrary console IDs into a remote space/player-position probe.
        var hasOpenUi = false;
        foreach (var key in openKeys)
        {
            if (!_ui.IsUiOpen(radarUid.Value, key, actor)) continue;
            hasOpenUi = true;
            break;
        }
        if (!hasOpenUi || Transform(radarUid.Value).MapUid is not { } reportMap) return;
        foreach (var key in _nextRequest.Keys.Where(k => k.Session == session && !uiUser.OpenInterfaces.ContainsKey(k.Radar)).ToArray())
            _nextRequest.Remove(key);
        _nextRequest[requestKey] = _timing.CurTime + TimeSpan.FromMilliseconds(100);

        var sourcesEv = new GetRadarSourcesEvent();
        RaiseLocalEvent(radarUid.Value, ref sourcesEv);

        try
        {
            // Reuse pooled sources list.
            _tempSourcesCache.Clear();
            if (sourcesEv.Sources != null)
                _tempSourcesCache.AddRange(sourcesEv.Sources);
            else
                _tempSourcesCache.Add(radarUid.Value);

            AssembleBlipsReport((EntityUid)radarUid, actor, _tempSourcesCache, radar);
            AssembleHitscanReport((EntityUid)radarUid, _tempSourcesCache, radar);

            var giveEv = new GiveBlipsEvent(_tempPaletteCache, _tempBlipsCache, _tempMissileCache, _tempHitscansCache,
                GetNetEntity(radarUid.Value), GetNetEntity(reportMap), _timing.CurTime);
            if (telemetry) _net.ServerSendMessage(new MsgRadarSnapshot { Snapshot = giveEv }, session.Channel);
            else RaiseNetworkEvent(giveEv, session);
        }
        finally
        {
            // A failed build/send must not retain an old report for another
            // console or recipient that reuses these buffers next.
            _tempBlipsCache.Clear();
            _tempMissileCache.Clear();
            _tempHitscansCache.Clear();
            _tempSourcesCache.Clear();
            _tempSourcePositions.Clear();
            _reportGridPoses.Clear();
            _tempPaletteCache.Clear();
            _paletteIndex.Clear();
        }
    }

    private void OnBlipShutdown(EntityUid blipUid, RadarBlipComponent component, ComponentShutdown args)
    {
        RemoveIndexedBlip(blipUid);
        var netBlipUid = GetNetEntity(blipUid);
        var removalEv = new BlipRemovalEvent(netBlipUid, _timing.CurTime);
        RaiseNetworkEvent(removalEv);
    }

    private void AssembleBlipsReport(EntityUid uid, EntityUid observer, List<EntityUid> sources, RadarConsoleComponent? component = null)
    {
        if (!Resolve(uid, ref component))
            return;

        var radarXform = Transform(uid);
        var radarGrid = radarXform.GridUid;
        var radarMapId = radarXform.MapID;
        var mechScanner = HasComp<MechRadarComponent>(uid);
        ReadSourcePositions(sources);
        _reportGridPoses.Clear();

        var blipQuery = GetBlipCandidates(radarMapId);

        while (blipQuery.MoveNext(out var blipUid, out var blip, out var blipXform, out var blipPhysics))
        {
            if (!blip.Enabled
                || blipXform.MapID != radarMapId
            )
                continue;

            var (position, rotation) = _xform.GetWorldPositionRotation(blipXform);
            var blipGrid = blipXform.GridUid;

            if (blip.RequireNoGrid && blipGrid != null // if we want no grid but we are on a grid
                || !blip.VisibleFromOtherGrids && blipGrid != radarGrid // or if we don't want to be visible from other grids but we're on another grid
            )
                continue; // don't show this blip

            if (TryComp<RadarInterferenceComponent>(blipUid, out var interference) &&
                (!TryComp<MechComponent>(blipUid, out var mech) || mech.PilotSlot.ContainedEntity != observer))
            {
                AppendInterference(blipXform.MapUid!.Value, position, blip.MaxDistance, interference);
                continue;
            }

            if (!NearAnySources(position, _tempSourcePositions, blip.MaxDistance) &&
                (!mechScanner || !HasComp<MechComponent>(blipUid) ||
                 !NearAnySources(position, _tempSourcePositions, MathF.Min(component.MaxRange, blip.MaxDistance * 1.7f))))
                continue;

            var netBlipUid = GetNetEntity(blipUid);

            var blipVelocity = _physics.GetMapLinearVelocity(blipUid, blipPhysics, blipXform);

            // due to PVS being a thing, things will break if we try to parent to not the map or a grid
            // Position, velocity and heading use the same map frame. A grid's movement must
            // not be applied twice to a projectile sample between reports.
            var coord = new EntityCoordinates(blipXform.MapUid!.Value, position);

            var gridCfg = (BlipConfig?)null;
            GridBlipAnchor? anchor = null;

            // we're parented to either the map or a grid and this is relative velocity so account for grid movement
            if (blipGrid != null)
            {
                // and hijack our shape if we want to
                gridCfg = blip.GridConfig;
                if (blipXform.Anchored)
                {
                    // A report executes without simulation/callbacks inside this loop.
                    // Share the grid pose across its doors/guns, never across reports,
                    // even when two reports are requested during the same tick.
                    if (!_reportGridPoses.TryGetValue(blipGrid.Value, out var pose))
                    {
                        var (_, gridRotation, inverse) = _xform.GetWorldPositionRotationInvMatrix(blipGrid.Value);
                        pose = (inverse, gridRotation);
                        _reportGridPoses.Add(blipGrid.Value, pose);
                    }
                    var local = new EntityCoordinates(blipGrid.Value, Vector2.Transform(position, pose.Inverse));
                    anchor = new(GetNetCoordinates(local), rotation - pose.Rotation);
                }
            }

            var config = blip.Config;
            if (mechScanner && uid != blipUid && HasComp<MechComponent>(blipUid))
            {
                config.MechContact = true;
                config.Label = MetaData(blipUid).EntityName;
            }

            var configIdx = GetOrAddConfig(config);
            ushort? gridConfigIdx = gridCfg is { } gridCf ? GetOrAddConfig(gridCf) : null;

            // ideally we would handle blips being culled by detection on server but detection grid culling is already clientside so might as well
            _tempBlipsCache.Add(new(netBlipUid,
                            GetNetCoordinates(coord),
                            blipVelocity,
                            rotation,
                            configIdx,
                            gridConfigIdx,
                            anchor));
        }
        _reportGridPoses.Clear();

        if (_debris.ActiveCount > 0)
            _debris.AppendRadarContacts(sources, component, _tempBlipsCache, GetOrAddConfig(DebrisContact));

        var missileQuery = EntityQueryEnumerator<TargetSeekingComponent, RadarBlipComponent, TransformComponent>();
        while (missileQuery.MoveNext(out var missile, out var seeker, out var missileBlip, out var missileBlipXform))
        {
            var netMissileUid = GetNetEntity(missile);
            var missileArc = MathHelper.DegreesToRadians(seeker.ScanArc);
            if (seeker.ArcLines && !HasComp<RadarInterferenceComponent>(seeker.CurrentTarget))
                _tempMissileCache.Add(new(netMissileUid,
                    (float)(seeker.MaxSpeed * 0.2),
                    missileArc));
        }
        // Check for SACLOS/mouse-guided missiles to add their directional lines to the console.
        var saclosQuery = EntityQueryEnumerator<TargetGuidedComponent, RadarBlipComponent, TransformComponent>();
        while (saclosQuery.MoveNext(out var missile, out var seeker, out var missileBlip, out var missileBlipXform))
        {
            var netMissileUid = GetNetEntity(missile);
            if (seeker.RadarLines)
                _tempMissileCache.Add(new(netMissileUid,
                    (float)(seeker.CurrentSpeed * 0.2),
                    0));
        }
    }

    private void AppendInterference(EntityUid map, Vector2 position, float maxDistance, RadarInterferenceComponent interference)
    {
        var size = Math.Clamp(interference.AreaSize, 8f, 256f);
        var radius = size * 0.5f;
        // All observers and repeated polls get the same cell. Independent offsets
        // around the true position would let observers recover it by averaging.
        var center = new Vector2(MathF.Floor(position.X / size), MathF.Floor(position.Y / size)) * size
            + new Vector2(radius);
        if (!NearAnySources(center, _tempSourcePositions, maxDistance))
            return;

        var config = new BlipConfig
        {
            Bounds = new Box2(-radius, -radius, radius, radius),
            Shape = RadarBlipShape.Interference,
            Color = (interference.Color ?? InterferenceColors[0]).WithAlpha(Math.Clamp(interference.Intensity, 0f, 1f)),
            RespectZoom = true,
        };
        var coordinates = GetNetCoordinates(new EntityCoordinates(map, center));
        _tempBlipsCache.Add(new(NetEntity.Invalid, coordinates, Vector2.Zero, Angle.Zero, GetOrAddConfig(config), null));
    }

    /// <summary>
    /// Gets or create palette index for blip config.
    /// </summary>
    private ushort GetOrAddConfig(BlipConfig config)
    {
        if (_paletteIndex.TryGetValue(config, out var index))
            return index;

        if (_tempPaletteCache.Count >= ushort.MaxValue)
        {
            Log.Error($"Blip config count overflow! Reached max {ushort.MaxValue}, but trying to add more.");
            return 0;
        }

        index = (ushort)_tempPaletteCache.Count;
        _tempPaletteCache.Add(config);
        _paletteIndex[config] = index;
        return index;
    }

    /// <summary>
    /// Assembles trajectory information for hitscan projectiles to be displayed on radar
    /// </summary>
    private void AssembleHitscanReport(EntityUid uid, List<EntityUid> sources, RadarConsoleComponent? component = null)
    {
        if (!Resolve(uid, ref component))
            return;

        ReadSourcePositions(sources);

        var hitscanQuery = EntityQueryEnumerator<HitscanRadarComponent>();

        while (hitscanQuery.MoveNext(out var hitscanUid, out var hitscan))
        {
            if (!hitscan.Enabled)
                continue;

            if (!NearAnySources(hitscan.StartPosition, _tempSourcePositions, component.MaxRange) && NearAnySources(hitscan.EndPosition, _tempSourcePositions, component.MaxRange))
                continue;

            _tempHitscansCache.Add(new(hitscan.StartPosition, hitscan.EndPosition, hitscan.LineThickness, hitscan.RadarColor));
        }
    }

    private void ReadSourcePositions(List<EntityUid> sources)
    {
        // A report has no simulation steps between these reads. Do not retain coordinates across reports/ticks.
        _tempSourcePositions.Clear();
        foreach (var source in sources)
        {
            if (TryComp<TransformComponent>(source, out var transform) && !TerminatingOrDeleted(source))
                _tempSourcePositions.Add(_xform.GetWorldPosition(transform));
        }
    }

    private static bool NearAnySources(Vector2 coord, List<Vector2> sourcePositions, float range)
    {
        var rsqr = range * range;
        foreach (var pos in sourcePositions)
        {
            if ((pos - coord).LengthSquared() < rsqr)
                return true;
        }
        return false;
    }
}
