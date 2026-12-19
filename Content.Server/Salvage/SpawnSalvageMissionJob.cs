using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Content.Server._NF.Salvage; // Frontier: job complete event
using Content.Server.Atmos;
using Content.Server.Atmos.Components;
using Content.Server.Atmos.EntitySystems;
using Robust.Shared.CPUJob.JobQueues;
using Content.Server.Ghost.Roles.Components;
using Content.Server.Parallax;
using Content.Server.Procedural;
using Content.Server.Salvage.Expeditions;
using Content.Server.Salvage.Expeditions.Structure;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Systems;
using Content.Server._NF.Shuttles.Components;
using Content.Shared.Atmos;
using Content.Shared.Construction.EntitySystems;
using Content.Shared.Dataset;
using Content.Shared.Gravity;
using Content.Shared.Parallax.Biomes;
using Content.Shared.Physics;
using Content.Shared.Procedural;
using Content.Shared.Procedural.Loot;
using Content.Shared.Salvage;
using Content.Shared.Salvage.Expeditions;
using Content.Shared.Salvage.Expeditions.Modifiers;
using Content.Shared.Shuttles.Components;
using Content.Shared.Storage;
using Content.Server.Weather;
using Content.Shared.Weather;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Timing;
using Robust.Shared.GameObjects;
using Content.Shared._Crescent.SpaceBiomes;

namespace Content.Server.Salvage;

public sealed class SpawnSalvageMissionJob : Job<bool>
{
    private readonly IEntityManager _entManager;
    private readonly Content.Server._DeepLagoon.Salvage.ExpeditionLootSystem _expeditionLoot;
    private readonly IGameTiming _timing;
    private readonly SharedMapSystem _mapManager;
    private readonly IPrototypeManager _prototypeManager;
    private readonly AnchorableSystem _anchorable;
    private readonly BiomeSystem _biome;
    private readonly WeatherSystem _weather;
    private readonly DungeonSystem _dungeon;
    private readonly MetaDataSystem _metaData;
    private readonly ShuttleSystem _shuttle;
    private readonly SalvageSystem _salvage;
    private readonly SharedTransformSystem _xforms;
    private readonly SharedMapSystem _map;

    public readonly EntityUid Station;
    public readonly EntityUid? CoordinatesDisk;
    private readonly EntityUid _dispatchConsole;
    private readonly SalvageMissionParams _missionParams;

    // Frontier: Used for saving state between async job
#pragma warning disable IDE1006 // suppressing _ prefix complaints to reduce merge conflict area
    private EntityUid mapUid = EntityUid.Invalid;
#pragma warning restore IDE1006
    // End Frontier

    // Mono
    private const float MassConstant = 50f; // Arbitrary, at this value massMultiplier = 0.65
    private const float MassMultiplierMin = 0.5f;
    private const float MassMultiplierMax = 5f;
    private const float StartupTime = 5.5f;
    private const float HyperSpaceTime = 50f;

    public SpawnSalvageMissionJob(
        double maxTime,
        IEntityManager entManager,
        IGameTiming timing,
        SharedMapSystem mapManager,
        IPrototypeManager protoManager,
        AnchorableSystem anchorable,
        BiomeSystem biome,
        WeatherSystem weather,
        DungeonSystem dungeon,
        ShuttleSystem shuttle,
        MetaDataSystem metaData,
        SalvageSystem salvage,
        SharedTransformSystem xform,
        SharedMapSystem map,
        EntityUid station,
        EntityUid dispatchConsole,
        EntityUid? coordinatesDisk,
        SalvageMissionParams missionParams,
        CancellationToken cancellation = default) : base(maxTime, cancellation)
    {
        _entManager = entManager;
        _expeditionLoot = entManager.System<Content.Server._DeepLagoon.Salvage.ExpeditionLootSystem>();
        _timing = timing;
        _mapManager = mapManager;
        _prototypeManager = protoManager;
        _anchorable = anchorable;
        _biome = biome;
        _weather = weather;
        _dungeon = dungeon;
        _shuttle = shuttle;
        _metaData = metaData;
        _salvage = salvage;
        _xforms = xform;
        _map = map;
        Station = station;
        _dispatchConsole = dispatchConsole;
        CoordinatesDisk = coordinatesDisk;
        _missionParams = missionParams;
    }

    protected override async Task<bool> Process()
    {
        // Frontier: gracefully handle expedition failures
        var success = false;
        Exception? generationError = null;
        try
        {
            // OnlyOnFaulted cancels its continuation on success and discards a false result.
            // Await the real result on the job's main-thread continuation instead.
            success = await InternalProcess();
        }
        catch (OperationCanceledException) when (Cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            generationError = exception;
        }
        finally
        {
            ExpeditionSpawnCompleteEvent ev = new(Station, success, _missionParams.Index);
            if (_entManager.EntityExists(Station))
                _entManager.EventBus.RaiseLocalEvent(Station, ev);
            if (generationError != null)
                Logger.GetSawmill("salvage").Error(
                    $"Expedition generation failed: type={_missionParams.MissionType} seed={_missionParams.Seed} difficulty={_missionParams.Difficulty} map={mapUid}: {generationError}");
            if (!success)
            {
                if (CoordinatesDisk is { } disk && _entManager.EntityExists(disk))
                    _entManager.QueueDeleteEntity(disk);

                // Invalidate station, expedition cancellation will be handled by task handler
                if (_entManager.TryGetComponent<SalvageExpeditionComponent>(mapUid, out var salvage))
                    salvage.Station = EntityUid.Invalid;

                if (mapUid.IsValid() && _entManager.EntityExists(mapUid))
                    _entManager.System<Content.Server._DeepLagoon.Performance.StagedMapDeletionSystem>().Queue(mapUid);
            }
        }
        return success;
        // End Frontier: gracefully handle expedition failures
    }

    private async Task<bool> InternalProcess() // Frontier: make process an internal function (for a try block indenting an entire), add "out EntityUid mapUid" param
    {
        Logger.GetSawmill("salvage").Debug( $"Spawning salvage mission with seed {_missionParams.Seed}");
        var config = _missionParams.MissionType;
        mapUid = _map.CreateMap(out var mapId, runMapInit: false); // Frontier: remove "var"
        MetaDataComponent? metadata = null;
        var grid = _entManager.EnsureComponent<MapGridComponent>(mapUid);
        _entManager.EnsureComponent<Content.Shared._DeepLagoon.Salvage.ExpeditionGroundComponent>(mapUid);
        var random = new Random(_missionParams.Seed);
        var destComp = _entManager.AddComponent<FTLDestinationComponent>(mapUid);
        destComp.BeaconsOnly = true;
        destComp.RequireCoordinateDisk = true;
        destComp.IgnoreCrossMapDriveRange = CoordinatesDisk.HasValue;
        // The destination is published only after objectives and loot are fully generated.
        destComp.Enabled = false;
        var missionName = _entManager.System<SharedSalvageSystem>().GetFTLName(
            _prototypeManager.Index<LocalizedDatasetPrototype>("NamesBorer"), _missionParams.Seed);
        _metaData.SetEntityName(
            mapUid,
            missionName);
        if (!CoordinatesDisk.HasValue)
            _entManager.AddComponent<FTLBeaconComponent>(mapUid);

        // Setup mission configs
        // As we go through the config the rating will deplete so we'll go for most important to least important.

        var mission = _entManager.System<SharedSalvageSystem>()
            .GetMission(_missionParams.MissionType, _missionParams.Difficulty, _missionParams.Seed);

        var missionWeather = _prototypeManager.Index<SalvageWeatherMod>(mission.Weather);
        var missionBiome = _prototypeManager.Index<SalvageBiomeModPrototype>(mission.Biome);
        BiomeComponent? biome = null;

        if (missionBiome.BiomePrototype != null)
        {
            biome = _entManager.AddComponent<BiomeComponent>(mapUid);
            var biomeSystem = _entManager.System<BiomeSystem>();
            biomeSystem.SetTemplate(mapUid, biome, _prototypeManager.Index<BiomeTemplatePrototype>(missionBiome.BiomePrototype));
            biomeSystem.SetSeed(mapUid, biome, mission.Seed);
            _entManager.Dirty(mapUid, biome);

            // Gravity
            var gravity = _entManager.EnsureComponent<GravityComponent>(mapUid);
            gravity.Enabled = true;
            _entManager.Dirty(mapUid, gravity, metadata);

            // Atmos
            var air = _prototypeManager.Index<SalvageAirMod>(mission.Air);
            // copy into a new array since the yml deserialization discards the fixed length
            var moles = new float[Atmospherics.AdjustedNumberOfGases];
            air.Gases.CopyTo(moles, 0);
            var atmos = _entManager.EnsureComponent<MapAtmosphereComponent>(mapUid);
            _entManager.System<AtmosphereSystem>().SetMapSpace(mapUid, air.Space, atmos);
            _entManager.System<AtmosphereSystem>().SetMapGasMixture(mapUid, new GasMixture(moles, mission.Temperature), atmos);

            if (!air.Space && _salvage.ExpeditionWeatherEnabled)
            {
                var weather = _entManager.EnsureComponent<WeatherComponent>(mapUid);
                _entManager.System<WeatherSystem>().SetWeather(mapId, _prototypeManager.Index<WeatherPrototype>(missionWeather.WeatherPrototype), null);
                _entManager.Dirty(mapUid, weather);
            }

            if (mission.Color != null)
            {
                var lighting = _entManager.EnsureComponent<MapLightComponent>(mapUid);
                lighting.AmbientLightColor = mission.Color.Value;
                _entManager.Dirty(mapUid, lighting);
            }
        }

        _mapManager.InitializeMap(mapId, unpause: false);
        _mapManager.SetPaused(mapId, true);

        // Setup expedition
        var expedition = _entManager.AddComponent<SalvageExpeditionComponent>(mapUid);
        expedition.Station = Station;
        expedition.DispatchConsole = _dispatchConsole;
        expedition.EndTime = _timing.CurTime + mission.Duration;
        expedition.MissionParams = _missionParams;
        expedition.Difficulty = _missionParams.Difficulty;
        if (CoordinatesDisk.HasValue)
        {
            expedition.DispatchedFromOutpost = true;
            expedition.DispatchDisk = CoordinatesDisk;
            expedition.MissionDuration = mission.Duration;
        }
        _expeditionLoot.InitializeBudget(mapUid, expedition.Difficulty);
        expedition.Rewards = mission.Rewards.Select(id => new EntProtoId(id)).ToList();

        // On Frontier, we cant share our locations it breaks ftl in a bad bad way
        // Don't want consoles to have the incorrect name until refreshed.
        /*var ftlUid = _entManager.CreateEntityUninitialized("FTLPoint", new EntityCoordinates(mapUid, grid.TileSizeHalfVector));
        _metaData.SetEntityName(ftlUid, SharedSalvageSystem.GetFTLName(_prototypeManager.Index<DatasetPrototype>("NamesBorer"), _missionParams.Seed));
        _entManager.InitializeAndStartEntity(ftlUid);*/

        // so we just gunna yeet them there instead why not. they chose this life.
        /*var stationData = _entManager.GetComponent<StationDataComponent>(Station);
        var shuttleUid = _stationSystem.GetLargestGrid(stationData);
        if (shuttleUid is { Valid : true } vesselUid)
        {
            var shuttle = _entManager.GetComponent<ShuttleComponent>(vesselUid);
            _shuttle.FTLToCoordinates(vesselUid, shuttle, new EntityCoordinates(mapUid, Vector2.Zero), 0f, 5.5f, 50f);
        }*/

        var landingPadRadius = 4; // Frontier: 24<4 - using this as a margin (4-16), not a radius
        var minDungeonOffset = landingPadRadius + 4;

        // We'll use the dungeon rotation as the spawn angle
        var dungeonRotation = _dungeon.GetDungeonRotation(_missionParams.Seed);

        Dungeon dungeon = default!; // Frontier: explicitly type as Dungeon

        Vector2 dungeonOffset = new Vector2(); // Frontier: needed for dungeon offset
        if (config != SalvageMissionType.Mining) // Frontier: why?
        {
            var maxDungeonOffset = minDungeonOffset + 12;
            var dungeonOffsetDistance = minDungeonOffset + (maxDungeonOffset - minDungeonOffset) * random.NextFloat();
            dungeonOffset = new Vector2(0f, dungeonOffsetDistance);
            dungeonOffset = dungeonRotation.RotateVec(dungeonOffset);
            var dungeonMod = _prototypeManager.Index<SalvageDungeonModPrototype>(mission.Dungeon);
            var dungeonConfig = _prototypeManager.Index(dungeonMod.Proto);
            var dungeons = await WaitAsyncTask(_dungeon.GenerateDungeonAsync(dungeonConfig, dungeonConfig.ID, mapUid, grid, (Vector2i) dungeonOffset, // Frontier: add dungeonConfig.ID
                    _missionParams.Seed));

            dungeon = dungeons.First();

            // Aborty
            if (dungeon.Rooms.Count == 0)
            {
                return false;
            }

            expedition.DungeonLocation = dungeonOffset;
        }

        // Frontier: get map bounding box
        Box2 dungeonBox = new Box2(dungeonOffset, dungeonOffset);
        // Mining expeditions use biome markers and do not create a dungeon.
        if (config != SalvageMissionType.Mining)
            foreach (var tile in dungeon.AllTiles)
            {
                dungeonBox = dungeonBox.ExtendToContain(tile);
                await SuspendIfOutOfTime();
            }

        var shuttleUid = CoordinatesDisk.HasValue ? null : _salvage.GetExpeditionDepartureGrid(Station);
        Box2 shuttleBox = new Box2();

        if (shuttleUid is { Valid: true } vesselUid &&
            _entManager.TryGetComponent<MapGridComponent>(vesselUid, out var gridComp))
        {
            shuttleBox = gridComp.LocalAABB;
        }

        // Frontier: offset ship spawn point from bounding boxes
        Vector2 dungeonProjection = new Vector2(dungeonBox.Width * (float) -Math.Sin(dungeonRotation) / 2, dungeonBox.Height * (float) Math.Cos(dungeonRotation) / 2); // Project boxes to get relevant offset for dungeon rotation.
        Vector2 shuttleProjection = new Vector2(shuttleBox.Width * (float) -Math.Sin(dungeonRotation) / 2, shuttleBox.Height * (float) Math.Cos(dungeonRotation) / 2); // Note: sine is negative because of CCW rotation (starting north, then west)
        Vector2 coords = dungeonBox.Center - dungeonProjection - dungeonOffset - shuttleProjection - shuttleBox.Center; // Coordinates to spawn the ship at to center it with the dungeon's bounding boxes
        coords = coords.Rounded(); // Ensure grid is aligned to map coords

        List<Vector2i> reservedTiles = new();

        // Frontier: no need for intersecting tiles, we offset the map

        // Vector2 clearBoxCenter = dungeonBox.Center - dungeonProjection - dungeonOffset - shuttleProjection;
        // float clearBoxHalfWidth = shuttleBox.Width / 2.0f + 4.0f;
        // float clearBoxHalfHeight = shuttleBox.Height / 2.0f + 4.0f;
        // Box2 shuttleClearBox = new Box2(clearBoxCenter.X - clearBoxHalfWidth,
        //     clearBoxCenter.Y - clearBoxHalfHeight,
        //     clearBoxCenter.X + clearBoxHalfWidth,
        //     clearBoxCenter.Y + clearBoxHalfHeight);

        // foreach (var tile in _map.GetTilesIntersecting(mapUid, grid, new Circle(Vector2.Zero, landingPadRadius), false))
        // {
        //     if (!_biome.TryGetBiomeTile(mapUid, grid, tile.GridIndices, out _))
        //         continue;

        //     reservedTiles.Add(tile.GridIndices);
        // }
        // End Frontier

        // Mission setup
        switch (config)
        {
            case SalvageMissionType.Mining:
                await SetupMining(mission, mapUid);
                break;
            case SalvageMissionType.Destruction:
                await SetupStructure(mission, dungeon, mapUid, grid, random);
                break;
            case SalvageMissionType.Elimination:
                await SetupElimination(mission, dungeon, mapUid, grid, random);
                break;
            default:
                throw new NotImplementedException();
        }

        // Handle loot
        // We'll always add this loot if possible
        foreach (var lootProto in _prototypeManager.EnumeratePrototypes<SalvageLootPrototype>())
        {
            await SuspendIfOutOfTime();
            if (!lootProto.Guaranteed)
                continue;
            await SpawnDungeonLoot(dungeon, missionBiome, lootProto, mapUid, grid, random, reservedTiles);
        }

        // All expedition entry points share this job. Reduce the completed native loot batch,
        // including filled crates, before any crew can travel to the destination.
        foreach (var _ in _entManager.System<Content.Server._DeepLagoon.Salvage.ExpeditionRtgSupplySystem>()
                     .ApplyGeneratedSupply(mapUid, new Random(unchecked(_missionParams.Seed ^ 0x525447))))
            await SuspendIfOutOfTime();

        destComp.Enabled = true;
        _entManager.Dirty(mapUid, destComp);
        // Generation yields; recheck the departure and only now announce/launch the ready surface.
        if (!CoordinatesDisk.HasValue)
        {
            if (shuttleUid is not { Valid: true } ship ||
                !_entManager.TryGetComponent<ShuttleComponent>(ship, out var shuttle) ||
                _entManager.HasComponent<ForceAnchorComponent>(ship) ||
                _salvage.IsExpeditionFtlBusy(ship) ||
                _salvage.IsExpeditionShuttleDocked(ship))
                throw new InvalidOperationException("Expedition shuttle is unavailable, anchored or docked.");

            MassAdjustFTLExpedStartup(ship, out var massStartupTime);
            if (_entManager.HasComponent<Content.Server._DeepLagoon.Voyages.SectorExpeditionShipComponent>(ship))
                _entManager.EventBus.RaiseLocalEvent(ship, new Content.Server._DeepLagoon.Voyages.SectorPlanetGeneratedEvent(ship, mapUid, _missionParams.Index));
            var landing = new EntityCoordinates(mapUid, coords);
            var sectorLanding = _entManager.HasComponent<Content.Server._DeepLagoon.Voyages.SectorExpeditionShipComponent>(ship);
            if (sectorLanding) landing = _entManager.System<Content.Server._DeepLagoon.Voyages.SectorExpeditionSystem>().PrepareSectorLanding(ship, mapUid, coords);
            _salvage.ClearPlanetLandingCooldown(ship);
            _shuttle.FTLToCoordinates(ship, shuttle, landing, 0f, massStartupTime, HyperSpaceTime, safeExpeditionReturn: sectorLanding);
            _entManager.System<Content.Server._DeepLagoon.Voyages.SectorExpeditionSystem>().ConfigurePlanetFlight(ship);
        }

        if (CoordinatesDisk is { } dispatchDisk)
        {
            // Publish the destination only after the map is ready to receive the crew.
            expedition.DispatchExpiresAt = _timing.CurTime + TimeSpan.FromMinutes(10);
            var landing = coords - dungeonRotation.RotateVec(new Vector2(0f, 96f));
            var beacon = _entManager.SpawnEntity("FTLPoint", new EntityCoordinates(mapUid, landing.Rounded()));
            _metaData.SetEntityName(beacon, missionName);
            if (_entManager.TryGetComponent<ShuttleDestinationCoordinatesComponent>(dispatchDisk, out var coordinates))
            {
                coordinates.Destination = mapUid;
                _entManager.Dirty(dispatchDisk, coordinates);
            }
        }

        _entManager.System<ShuttleConsoleSystem>().RefreshShuttleConsoles();

        return true;
    }

    private void MassAdjustFTLExpedStartup(EntityUid? shuttleUid, out float massStartupTime)
    {
        var massMultiplier = 1f;
        if (_entManager.TryGetComponent(shuttleUid, out PhysicsComponent? shuttlePhysics))
        {
            var mass = shuttlePhysics.Mass;
            massMultiplier = float.Log(float.Sqrt(mass / MassConstant + float.E));
            massMultiplier = float.Clamp(massMultiplier, MassMultiplierMin, MassMultiplierMax);
        }
        massStartupTime = StartupTime * massMultiplier;
    }

    private async Task SpawnDungeonLoot(Dungeon? dungeon, SalvageBiomeModPrototype biomeMod, SalvageLootPrototype loot, EntityUid gridUid, MapGridComponent grid, Random random, List<Vector2i> reservedTiles)
    {
        for (var i = 0; i < loot.LootRules.Count; i++)
        {
            var rule = loot.LootRules[i];

            switch (rule)
            {
                case BiomeMarkerLoot biomeLoot:
                    {
                        if (_entManager.TryGetComponent<BiomeComponent>(gridUid, out var biome) &&
                            biomeLoot.Prototype.TryGetValue(biomeMod.ID, out var mod))
                        {
                            _biome.AddMarkerLayer(gridUid, biome, mod);
                        }
                    }
                    break;
                case BiomeTemplateLoot biomeLoot:
                    {
                        if (_entManager.TryGetComponent<BiomeComponent>(gridUid, out var biome))
                        {
                            _biome.AddTemplate(gridUid, biome, "Loot", _prototypeManager.Index<BiomeTemplatePrototype>(biomeLoot.Prototype), i);
                        }
                    }
                    break;
            }
            await SuspendIfOutOfTime();
        }
    }

    #region Mission Specific

    private async Task SetupMining(
        SalvageMission mission,
        EntityUid gridUid)
    {
        var faction = _prototypeManager.Index<SalvageFactionPrototype>(mission.Faction);

        if (_entManager.TryGetComponent<BiomeComponent>(gridUid, out var biome))
        {
            // TODO: Better
            for (var i = 0; i < _salvage.GetDifficulty(mission.Difficulty); i++)
            {
                _biome.AddMarkerLayer(gridUid, biome, faction.Configs["Mining"]);
                await SuspendIfOutOfTime();
            }
        }
    }

    private async Task SetupStructure(
        SalvageMission mission,
        Dungeon dungeon,
        EntityUid gridUid,
        MapGridComponent grid,
        Random random)
    {
        var structureComp = _entManager.EnsureComponent<SalvageStructureExpeditionComponent>(gridUid);
        var availableRooms = dungeon.Rooms.ToList();
        var faction = _prototypeManager.Index<SalvageFactionPrototype>(mission.Faction);
        await SpawnMobsRandomRooms(mission, dungeon, faction, grid, random);

        var structureCount = _salvage.GetStructureCount(mission.Difficulty);
        var shaggy = faction.Configs["DefenseStructure"];
        var validSpawns = new List<Vector2i>();

        // Spawn the objectives
        for (var i = 0; i < structureCount; i++)
        {
            var structureRoom = availableRooms[random.Next(availableRooms.Count)];
            validSpawns.Clear();
            validSpawns.AddRange(structureRoom.Tiles);
            random.Shuffle(validSpawns);

            while (validSpawns.Count > 0)
            {
                await SuspendIfOutOfTime();
                var spawnTile = validSpawns[^1];
                validSpawns.RemoveAt(validSpawns.Count - 1);

                if (!_anchorable.TileFree(grid, spawnTile, (int) CollisionGroup.MachineLayer,
                        (int) CollisionGroup.MachineMask)) // Frontier: MachineLayer<MachineMask
                {
                    continue;
                }

                var spawnPosition = _map.GridTileToLocal(mapUid, grid, spawnTile);
                var uid = _expeditionLoot.SpawnBiomeEntity(shaggy, spawnPosition);
                _entManager.AddComponent<SalvageStructureComponent>(uid);
                structureComp.Structures.Add(uid);
                _entManager.GetComponent<SalvageExpeditionComponent>(mapUid).ObjectivesTotal++;
                break;
            }
        }
    }

    private async Task SetupElimination(
        SalvageMission mission,
        Dungeon dungeon,
        EntityUid gridUid,
        MapGridComponent grid,
        Random random)
    {
        // spawn megafauna in a random place
        var roomIndex = random.Next(dungeon.Rooms.Count);
        var room = dungeon.Rooms[roomIndex];
        var tile = room.Tiles.ElementAt(random.Next(room.Tiles.Count));
        var position = _map.GridTileToLocal(mapUid, grid, tile);

        var faction = _prototypeManager.Index<SalvageFactionPrototype>(mission.Faction);
        var prototype = faction.Configs["Megafauna"];
        var uid = _expeditionLoot.SpawnBiomeEntity(prototype, position);
        // not removing ghost role since its 1 megafauna, expect that you won't be able to cheese it.
        var eliminationComp = _entManager.EnsureComponent<SalvageEliminationExpeditionComponent>(gridUid);
        eliminationComp.Megafauna.Add(uid);
        _entManager.GetComponent<SalvageExpeditionComponent>(gridUid).ObjectivesTotal++;

        // spawn less mobs than usual since there's megafauna to deal with too
        await SpawnMobsRandomRooms(mission, dungeon, faction, grid, random, 0.5f);
    }

    private async Task SpawnMobsRandomRooms(SalvageMission mission, Dungeon dungeon, SalvageFactionPrototype faction, MapGridComponent grid, Random random, float scale = 1f)
    {
        // scale affects how many groups are spawned, not the size of the groups themselves
        var groupSpawns = _salvage.GetSpawnCount(mission.Difficulty) * scale;
        var groupSum = faction.MobGroups.Sum(o => o.Prob);
        var validSpawns = new List<Vector2i>();

        for (var i = 0; i < groupSpawns; i++)
        {
            var roll = random.NextFloat() * groupSum;
            var value = 0f;

            foreach (var group in faction.MobGroups)
            {
                value += group.Prob;

                if (value < roll)
                    continue;

                var mobGroupIndex = random.Next(faction.MobGroups.Count);
                var mobGroup = faction.MobGroups[mobGroupIndex];

                var spawnRoomIndex = random.Next(dungeon.Rooms.Count);
                var spawnRoom = dungeon.Rooms[spawnRoomIndex];
                validSpawns.Clear();
                validSpawns.AddRange(spawnRoom.Tiles);
                random.Shuffle(validSpawns);

                foreach (var entry in EntitySpawnCollection.GetSpawns(mobGroup.Entries, random))
                {
                    await SuspendIfOutOfTime();
                    while (validSpawns.Count > 0)
                    {
                        await SuspendIfOutOfTime();
                        var spawnTile = validSpawns[^1];
                        validSpawns.RemoveAt(validSpawns.Count - 1);

                        if (!_anchorable.TileFree(grid, spawnTile, (int)CollisionGroup.MachineLayer,
                                (int)CollisionGroup.MachineLayer))
                        {
                            continue;
                        }

                        var spawnPosition = _map.GridTileToLocal(mapUid, grid, spawnTile); // Frontier: grid<_map

                        var uid = _entManager.CreateEntityUninitialized(entry, spawnPosition);
                        _entManager.RemoveComponent<GhostTakeoverAvailableComponent>(uid);
                        _entManager.RemoveComponent<GhostRoleComponent>(uid);
                        _expeditionLoot.InitializeGenerated(uid);

                        break;
                    }
                }

                await SuspendIfOutOfTime();
                break;
            }
        }
    }

    #endregion
}
