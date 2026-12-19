using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server._NF.CryoSleep;
using Content.Server.GameTicking;
using Content.Server.Station.Systems;
using Content.Shared._DeepLagoon.Apartments;
using Content.Shared.Administration.Logs;
using Content.Shared.Access.Components;
using Content.Shared.Buckle.Components;
using Content.Shared.Database;
using Content.Shared.Gateway;
using Content.Shared.Ghost;
using Content.Shared.Interaction;
using Content.Shared.Maps;
using Content.Shared.Mind.Components;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Physics;
using Content.Shared.Popups;
using Content.Shared.Roles.Jobs;
using Content.Shared.Body.Organ;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;

namespace Content.Server._DeepLagoon.Apartments;

/// <summary>Explicit, character-bound transport across the residential teleport boundary.</summary>
public sealed class ApartmentHubSystem : EntitySystem
{
    [Dependency] private ApartmentSystem _apartments = default!;
    [Dependency] private GameTicker _ticker = default!;
    [Dependency] private SharedJobSystem _jobs = default!;
    [Dependency] private StationSystem _stations = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedAppearanceSystem _appearance = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedMapSystem _maps = default!;
    [Dependency] private TurfSystem _turf = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private ISharedAdminLogManager _admin = default!;

    private static readonly SoundSpecifier TravelSound = new SoundPathSpecifier("/Audio/Effects/teleport_arrival.ogg");

    public bool EnabledForRound => (_ticker.CurrentPreset ?? _ticker.Preset)?.ID is not ("MonoRogueTSFHyperwar" or "MonoCrocus");

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<ApartmentHubGateComponent, ComponentStartup>((uid, _, _) =>
            _appearance.SetData(uid, GatewayVisuals.Active, true));
        SubscribeLocalEvent<ApartmentHubGateComponent, ActivateInWorldEvent>(OnActivate);
        SubscribeLocalEvent<MindContainerComponent, GetAccessTagsEvent>(OnHubAccess);
    }

    private void OnHubAccess(EntityUid uid, MindContainerComponent component, ref GetAccessTagsEvent args)
    {
        if (Transform(uid).GridUid is not { } grid || !HasComp<ApartmentHubComponent>(grid)) return;
        var gates = EntityQueryEnumerator<ApartmentHubGateComponent>();
        while (gates.MoveNext(out var target, out var gate))
        {
            if (!gate.Station || !Allows(uid, gate) || !MatchesSpawnStation(uid, target)) continue;
            if (gate.Route.Length != 0) args.Tags.Add("DLApartmentHub_" + gate.Route);
        }
    }

    public string? Company(EntityUid body) =>
        TryComp<MindContainerComponent>(body, out var mind) && _jobs.MindTryGetJob(mind.Mind, out var job)
            ? job.AssignedCompany.Id : null;

    private bool Allows(EntityUid body, ApartmentHubGateComponent gate) =>
        TryComp<MindContainerComponent>(body, out var mind) && _jobs.MindTryGetJob(mind.Mind, out var job) &&
        (gate.Companies.Contains(job.AssignedCompany.Id) || gate.Jobs.Contains(job.ID));

    // The hub door and both directions of travel must agree on the station for shared jobs.
    private bool MatchesSpawnStation(EntityUid body, EntityUid stationGate) =>
        !TryComp<PlayerJobComponent>(body, out var job) || job.SpawnStation is not { } station ||
        _stations.GetOwningStation(stationGate) == station;

    /// <summary>Original station disambiguates civilian jobs shared by Central and Zvezda.</summary>
    public string? Group(EntityUid body)
    {
        if (TryComp<PlayerJobComponent>(body, out var job) && job.SpawnStation is { } station)
        {
            var endpoints = EntityQueryEnumerator<ApartmentHubGateComponent>();
            while (endpoints.MoveNext(out var uid, out var gate))
                if (gate.Station && ValidGate(uid) && Allows(body, gate) && _stations.GetOwningStation(uid) == station)
                    return gate.Group;
        }
        var group = Company(body) switch
        {
            "Colonial" or "TSF" or "TSFCivilian" => "central",
            "MMC" or "USSP" or "TheViperGroup" => "industrial",
            "PDV" or "PDVCivilian" => "frontier",
            _ => null,
        };
        if (group != null) return group;
        if (TryComp<MindContainerComponent>(body, out var mind) && _jobs.MindTryGetJob(mind.Mind, out var role))
            return role.ID switch
            {
                "Contractor" or "CCServiceWorker" => "central",
                "Godfather" or "Fugitive" => "frontier",
                _ => null,
            };
        return null;
    }

    public bool CanUseElevator(EntityUid body, EntityUid panel) =>
        !TryComp<ApartmentHubElevatorComponent>(panel, out var elevator) || Group(body) == elevator.Group;

    public bool HasStationGate(EntityUid body, EntityUid station)
    {
        if (!EnabledForRound) return false;
        var gates = EntityQueryEnumerator<ApartmentHubGateComponent>();
        while (gates.MoveNext(out var uid, out var gate))
            if (gate.Station && ValidGate(uid) && Allows(body, gate) && _stations.GetOwningStation(uid) == station)
                return true;
        return false;
    }

    public bool ValidGate(EntityUid uid)
    {
        if (TerminatingOrDeleted(uid) || MetaData(uid).EntityPaused) return false;
        var transform = Transform(uid);
        return transform.Anchored && transform.GridUid is { } grid && transform.ParentUid == grid &&
            TryComp<MapGridComponent>(grid, out var mapGrid) && !_maps.GetTileRef(grid, mapGrid, transform.Coordinates).Tile.IsEmpty;
    }

    private bool TryDestination(EntityUid body, EntityUid source, ApartmentHubGateComponent gate, out EntityUid destination)
    {
        destination = default;
        if (gate.Station && !MatchesSpawnStation(body, source)) return false;

        EntityUid? found = null;
        var gates = EntityQueryEnumerator<ApartmentHubGateComponent, TransformComponent>();
        while (gates.MoveNext(out var uid, out var candidate, out var transform))
        {
            if (uid == source || candidate.Station == gate.Station || candidate.Group != gate.Group ||
                candidate.Route != gate.Route || !ValidGate(uid)) continue;
            if (candidate.Station)
            {
                if (!Allows(body, candidate) || !MatchesSpawnStation(body, uid)) continue;
            }
            else if (!HasComp<ApartmentHubComponent>(transform.GridUid)) continue;
            if (found != null) return false;
            found = uid;
        }
        if (found is not { } target) return false;
        destination = target;
        return true;
    }

    private bool TryArrival(EntityUid gate, out EntityCoordinates coordinates)
    {
        coordinates = default;
        var transform = Transform(gate);
        if (transform.GridUid is not { } grid || !TryComp<MapGridComponent>(grid, out var mapGrid)) return false;
        // Try adjacent cells first so the traveller does not obscure the gate.
        foreach (var offset in new[] { new Vector2(0, -1), new Vector2(1, 0), new Vector2(-1, 0), new Vector2(0, 1), Vector2.Zero })
        {
            var point = new EntityCoordinates(grid, transform.LocalPosition + offset);
            var tile = _maps.GetTileRef(grid, mapGrid, point);
            if (_turf.IsSpace(tile) || _turf.IsTileBlocked(tile, CollisionGroup.MobMask)) continue;
            coordinates = point;
            return true;
        }
        return false;
    }

    private void OnActivate(EntityUid uid, ApartmentHubGateComponent gate, ActivateInWorldEvent args)
    {
        if (args.Handled || !args.Complex) return;
        args.Handled = true;
        var error = Travel(args.User, uid);
        if (error != null) _popup.PopupEntity(error, uid, args.User);
    }

    public string? Travel(EntityUid body, EntityUid source)
    {
        if (!EnabledForRound) return "Жилой хаб недоступен в этом режиме.";
        if (!_apartments.Enabled || !TryComp<ApartmentHubGateComponent>(source, out var gate) || !ValidGate(source) ||
            !TryComp<ActorComponent>(body, out var actor) || actor.PlayerSession.AttachedEntity != body ||
            HasComp<GhostComponent>(body) || !TryComp<MobStateComponent>(body, out var mob) || mob.CurrentState != MobState.Alive ||
            Transform(body).GridUid != Transform(source).GridUid || !_interaction.InRangeUnobstructed(body, source) ||
            _containers.IsEntityInContainer(body) || HasComp<ApartmentTripPendingComponent>(body) ||
            (TryComp<BuckleComponent>(body, out var buckle) && buckle.Buckled))
            return "Встаньте рядом с гейтом, закончив предыдущую поездку.";
        if (Group(body) != gate.Group || (gate.Station && !Allows(body, gate)))
            return "Гейт недоступен фракции вашего персонажа.";
        if (!gate.Station && !HasComp<ApartmentHubComponent>(Transform(source).GridUid))
            return "Гейт расположен вне жилого хаба.";
        if (!TryDestination(body, source, gate, out var destination) || !TryArrival(destination, out var arrival))
            return "Гейт назначения недоступен.";

        // Carried containers must not bypass the per-character access check.
        var children = new Stack<EntityUid>();
        children.Push(body);
        while (children.TryPop(out var parent))
        {
            var enumerator = Transform(parent).ChildEnumerator;
            while (enumerator.MoveNext(out var child))
            {
                // A synthetic's installed positronic brain has MobState too. It is not a carried passenger.
                if (HasComp<MobStateComponent>(child) &&
                    (!TryComp<OrganComponent>(child, out var organ) || organ.Body != body || HasComp<ActorComponent>(child)))
                    return "Для перехода освободите переносимых существ.";
                children.Push(child);
            }
        }
        var from = Transform(body).Coordinates;
        if (!gate.Station && _apartments.ResidentialReturnNeedsSave(body))
        {
            EnsureComp<ApartmentTripPendingComponent>(body);
            _popup.PopupEntity("Сохраняем квартирные вещи перед переходом…", source, body);
            _ = CompleteResidentialReturn(body, source);
            return null;
        }
        _audio.PlayPvs(TravelSound, source);
        if (_apartments.TravelWithResidentialGear(body, arrival, gate.Station) is { } error) return error;
        _audio.PlayPvs(TravelSound, destination);
        _admin.Add(LogType.Teleport, LogImpact.Low,
            $"{ToPrettyString(body):player} used apartment gate {ToPrettyString(source)} to {ToPrettyString(destination)} from {from} to {arrival}");
        return null;
    }

    private async Task CompleteResidentialReturn(EntityUid body, EntityUid source)
    {
        string? error = null;
        try
        {
            if (!await _apartments.PrepareResidentialReturn(body))
                error = "Не удалось сохранить квартирные вещи. Переход отменён; вещи сохранены для повторной попытки.";
        }
        catch (Exception exception)
        {
            Log.Error($"Apartment gate return preparation failed: {exception}");
            error = "Переход отменён: не удалось подготовить сохранение вещей.";
        }
        finally
        {
            if (Exists(body)) RemComp<ApartmentTripPendingComponent>(body);
        }
        if (!Exists(body) || !TryComp<ActorComponent>(body, out var actor) || actor.PlayerSession.AttachedEntity != body) return;
        if (error == null) error = Travel(body, source); // Revalidate role, body, both gates and arrival after the await.
        if (error != null) _popup.PopupEntity(error, Exists(source) ? source : body, body);
    }
}
