using Content.Shared.Audio;
using Content.Shared.CCVar;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Shared.Audio;
using Robust.Shared.Log;
using Robust.Shared.Configuration;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Random;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using System.Linq;
using System.Numerics;
using Robust.Client.GameObjects;
using Robust.Shared.Audio.Effects;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Player;

namespace Content.Client.Audio;

/// <summary>
/// Samples nearby <see cref="AmbientSoundComponent"/> and plays audio.
/// </summary>
public sealed partial class AmbientSoundSystem : SharedAmbientSoundSystem
{
    [Dependency] private AmbientSoundTreeSystem _treeSys = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedTransformSystem _xformSystem = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IGameTiming _gameTiming = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IRobustRandom _random = default!;

    protected override void QueueUpdate(EntityUid uid, AmbientSoundComponent ambience)
        => _treeSys.QueueTreeUpdate(uid, ambience);

    private AmbientSoundOverlay? _overlay;
    private int _maxAmbientCount;
    private bool _overlayEnabled;
    private float _maxAmbientRange;
    private Vector2 MaxAmbientVector => new(_maxAmbientRange, _maxAmbientRange);

    private float _cooldown;
    private TimeSpan _targetTime = TimeSpan.Zero;
    private float _ambienceVolume = 0.0f;

    private static AudioParams _params = AudioParams.Default
        .WithVariation(0.01f)
        .WithLoop(true)
        .WithMaxDistance(7f);

    /// <summary>
    /// How many times we can be playing 1 particular sound at once.
    /// </summary>
    private int MaxSingleSound => (int) (_maxAmbientCount / (16.0f / 6.0f));

    private readonly Dictionary<Entity<AmbientSoundComponent>, (EntityUid? Stream, SoundSpecifier Sound, string Path)> _playingSounds = new();
    private readonly Dictionary<string, int> _playingCount = new();
    private readonly Dictionary<string, List<Source>> _nearby = new();
    private readonly List<List<Source>> _sourceLists = new();

    public bool OverlayEnabled
    {
        get => _overlayEnabled;
        set
        {
            if (_overlayEnabled == value) return;
            _overlayEnabled = value;
            var overlayManager = IoCManager.Resolve<IOverlayManager>();

            if (_overlayEnabled)
            {
                _overlay = new AmbientSoundOverlay(EntityManager, this, EntityManager.System<EntityLookupSystem>());
                overlayManager.AddOverlay(_overlay);
            }
            else
            {
                overlayManager.RemoveOverlay(_overlay!);
                _overlay = null;
            }
        }
    }

    /// <summary>
    /// Is this AmbientSound actively playing right now?
    /// </summary>
    /// <param name="component"></param>
    /// <returns></returns>
    public bool IsActive(Entity<AmbientSoundComponent> component)
    {
        return _playingSounds.ContainsKey(component);
    }

    public override void Initialize()
    {
        base.Initialize();
        UpdatesOutsidePrediction = true;
        UpdatesAfter.Add(typeof(AmbientSoundTreeSystem));

        Subs.CVar(_cfg, CCVars.AmbientCooldown, SetCooldown, true);
        Subs.CVar(_cfg, CCVars.MaxAmbientSources, SetAmbientCount, true);
        Subs.CVar(_cfg, CCVars.AmbientRange, SetAmbientRange, true);
        Subs.CVar(_cfg, CCVars.AmbienceVolume, SetAmbienceGain, true);
        SubscribeLocalEvent<AmbientSoundComponent, ComponentShutdown>(OnShutdown);
    }

    private void OnShutdown(EntityUid uid, AmbientSoundComponent component, ComponentShutdown args)
        => StopPlaying((uid, component));

    private void StopPlaying(Entity<AmbientSoundComponent> source)
    {
        if (!_playingSounds.Remove(source, out var sound))
            return;

        _audio.Stop(sound.Stream);
        _playingCount[sound.Path] -= 1;
        if (_playingCount[sound.Path] == 0)
            _playingCount.Remove(sound.Path);
    }

    private void SetAmbienceGain(float value)
    {
        _ambienceVolume = SharedAudioSystem.GainToVolume(value);

        foreach (var (ent, values) in _playingSounds)
        {
            if (values.Stream == null)
                continue;

            var stream = values.Stream;
            _audio.SetVolume(stream, _params.Volume + ent.Comp.Volume + _ambienceVolume);
        }
    }
    private void SetCooldown(float value) => _cooldown = value;
    private void SetAmbientCount(int value) => _maxAmbientCount = value;
    private void SetAmbientRange(float value) => _maxAmbientRange = value;

    public override void Shutdown()
    {
        base.Shutdown();
        ClearSounds();
    }

    private int PlayingCount(string countSound)
    {
        var count = 0;

        foreach (var (_, (_, sound, path)) in _playingSounds)
        {
            if (path.Equals(countSound))
                count++;
        }

        return count;
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (!_gameTiming.IsFirstTimePredicted)
            return;

        if (_cooldown <= 0f)
            return;

        if (_gameTiming.CurTime < _targetTime)
            return;

        _targetTime = _gameTiming.CurTime + TimeSpan.FromSeconds(_cooldown);

        var player = _playerManager.LocalEntity;
        if (!TryComp(player, out TransformComponent? xform))
        {
            ClearSounds();
            return;
        }

        ProcessNearbyAmbience(xform);
    }

    private void ClearSounds()
    {
        foreach (var (stream, _, _) in _playingSounds.Values)
        {
            _audio.Stop(stream);
        }

        _playingSounds.Clear();
        _playingCount.Clear();
    }

    private readonly record struct Source(Entity<AmbientSoundComponent> Entity, float DistanceSquared, bool Playing);

    private readonly struct QueryState
    {
        public readonly AmbientSoundSystem System;
        public readonly EntityQuery<MetaDataComponent> Metadata;
        public readonly Vector2 MapPos;
        public readonly TransformComponent Player;

        public QueryState(Vector2 mapPos, TransformComponent player, AmbientSoundSystem system)
        {
            MapPos = mapPos;
            Player = player;
            System = system;
            Metadata = system.GetEntityQuery<MetaDataComponent>();
        }
    }

    private static bool Callback(
        ref QueryState state,
        in ComponentTreeEntry<AmbientSoundComponent> value)
    {
        var (ambientComp, xform) = value;

        DebugTools.Assert(ambientComp.Enabled);

        var delta = xform.ParentUid == state.Player.ParentUid
            ? xform.LocalPosition - state.Player.LocalPosition
            : state.System._xformSystem.GetWorldPosition(xform) - state.MapPos;

        var distanceSquared = delta.LengthSquared();
        if (distanceSquared >= ambientComp.Range * ambientComp.Range || state.Metadata.GetComponent(value.Uid).EntityPaused)
            return true;

        string key;

        if (ambientComp.Sound is SoundPathSpecifier path)
            key = path.Path.ToString();
        else
            key = ((SoundCollectionSpecifier)ambientComp.Sound).Collection ?? string.Empty;

        var system = state.System;
        if (!system._nearby.TryGetValue(key, out var sources))
        {
            // Reuse the lists even at capacity, when movement can change the nearest sources.
            if (system._nearby.Count == system._sourceLists.Count)
                system._sourceLists.Add(new List<Source>());
            sources = system._sourceLists[system._nearby.Count];
            system._nearby.Add(key, sources);
        }

        Entity<AmbientSoundComponent> source = (value.Uid, ambientComp);
        sources.Add(new Source(source, distanceSquared, system.IsActive(source)));
        return true;
    }

    /// <summary>
    /// Get a list of ambient components in range and determine which ones to start playing.
    /// </summary>
    private void ProcessNearbyAmbience(TransformComponent playerXform)
    {
        var query = GetEntityQuery<TransformComponent>();
        var metaQuery = GetEntityQuery<MetaDataComponent>();
        var mapPos = _xformSystem.GetMapCoordinates(playerXform);

        // Remove out-of-range ambiences
        foreach (var (ent, sound) in _playingSounds)
        {
            var owner = ent.Owner;
            var comp = ent.Comp;

            if (comp.Enabled &&
                // Don't keep playing sounds that have changed since.
                sound.Sound == comp.Sound &&
                query.TryGetComponent(owner, out var xform) &&
                xform.MapID == playerXform.MapID &&
                !metaQuery.GetComponent(owner).EntityPaused)
            {
                // TODO: This is just trydistance for coordinates.
                var distance = (xform.ParentUid == playerXform.ParentUid)
                    ? xform.LocalPosition - playerXform.LocalPosition
                    : _xformSystem.GetWorldPosition(xform) - mapPos.Position;

                if (distance.LengthSquared() < comp.Range * comp.Range)
                    continue;
            }

            StopPlaying(ent);
        }

        var pos = mapPos.Position;
        var state = new QueryState(pos, playerXform, this);
        var worldAabb = new Box2(pos - MaxAmbientVector, pos + MaxAmbientVector);
        _treeSys.QueryAabb(ref state, Callback, mapPos.MapId, worldAabb);

        foreach (var (key, sources) in _nearby)
        {
            UpdateGroup(key, sources);
            sources.Clear();
        }
        _nearby.Clear();

        DebugTools.Assert(_playingCount.All(x => x.Value == PlayingCount(x.Key)));
    }

    private void UpdateGroup(string key, List<Source> sources)
    {
        // A group may replace its own streams or take free slots, never evict a different sound.
        var playing = _playingCount.GetValueOrDefault(key);
        var limit = Math.Clamp(_maxAmbientCount - _playingSounds.Count + playing, 0, MaxSingleSound);
        if (limit == 0 && playing == 0)
            return;

        if (sources.Count > limit)
        {
            sources.Sort(static (a, b) =>
            {
                var distance = a.DistanceSquared.CompareTo(b.DistanceSquared);
                if (distance != 0)
                    return distance;

                // Keep a loop running on a tie, independent of tree traversal order.
                return a.Playing != b.Playing ? b.Playing.CompareTo(a.Playing) : a.Entity.Owner.CompareTo(b.Entity.Owner);
            });

            for (var i = limit; i < sources.Count; i++)
            {
                if (sources[i].Playing)
                    StopPlaying(sources[i].Entity);
            }
        }

        playing = _playingCount.GetValueOrDefault(key);
        foreach (var source in sources)
        {
            if (playing >= limit)
                break;
            if (source.Playing)
                continue;

            var (uid, comp) = source.Entity;
            var audioParams = _params
                .AddVolume(comp.Volume + _ambienceVolume)
                .WithPlayOffset(_random.NextFloat(0.0f, 100.0f))
                .WithMaxDistance(comp.Range);

            var stream = _audio.PlayEntity(comp.Sound, Filter.Local(), uid, false, audioParams);
            if (stream == null)
                continue;

            _playingSounds[source.Entity] = (stream.Value.Entity, comp.Sound, key);
            _playingCount[key] = ++playing;
        }
    }
}
