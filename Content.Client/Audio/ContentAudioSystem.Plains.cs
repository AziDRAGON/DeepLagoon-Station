using Robust.Client.ResourceManagement;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Components;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Player;

namespace Content.Client.Audio;

public sealed partial class ContentAudioSystem
{
    private const string PlainsExploreSlot = "/Audio/_Crescent/Ambient/InnerRing/inner_ring_1.ogg";
    private const string PlainsExplore = "/Audio/_Local/Plains/explore.ogg";
    private const string PlainsBattle = "/Audio/_Local/Plains/battle.ogg";
    private const float ExploreTrim = 0.4466836f; // -7 dB amplitude after the source gain limit.

    // Keep the biome prototype and its playlist. Both streams are needed only during a transition.
    private bool _plains;
    private EntityUid? _battleStream;
    private float _battleMix;
    private float _introGain = 1f;

    private bool TrySelectPlains(string path)
    {
        return path == PlainsExploreSlot && _currentlyPlaying == MusicType.Biome &&
               _musicProto?.ID is "BiomeDefault" or "BiomeInnerRing" &&
               _lastBiome?.Id is null or "BiomeDefault" or "BiomeInnerRing" &&
               _resourceCache.TryGetResource<AudioResource>(PlainsExplore, out _);
    }

    private bool TryBlendPlains(bool combat)
    {
        if (combat == _lastCombatState)
            return true;

        // A reversal only changes direction. Neither source is restarted or sought.
        if (combat && _battleStream == null)
        {
            if (!TryJoinPlains(_ambientMusicStream, PlainsBattle, out _battleStream))
                return false;

            _initialStationMusicBool = false;
            _replayAmbientMusicBool = false;
        }
        else if (!combat && _ambientMusicStream == null &&
                 !TryJoinPlains(_battleStream, PlainsExplore, out _ambientMusicStream))
            return false;

        _lastCombatState = combat;
        return true;
    }

    private bool TryJoinPlains(EntityUid? from, string path, out EntityUid? joined)
    {
        joined = null;
        if (!TryComp<AudioComponent>(from, out var current) || !current.Playing ||
            !_resourceCache.TryGetResource<AudioResource>(path, out var resource) ||
            Math.Abs(resource.AudioStream.Length.TotalSeconds - _timeUntilNextAmbientTrack) > 0.02)
            return false;

        // Fetch the playhead after loading. The local variant is aligned to Explore offline.
        var next = _audio.PlayGlobal(new ResolvedPathSpecifier(path),
            Filter.Local(),
            false,
            AudioParams.Default.WithVolume(float.NegativeInfinity));
        if (next == null)
            return false;

        var position = current.PlaybackPosition;
        if (!current.Playing || !next.Value.Component.Playing || position >= _timeUntilNextAmbientTrack - 0.02f)
        {
            _audio.Stop(next.Value.Entity);
            return false;
        }

        // Also moves the engine's timed despawn to the new end of the stream.
        _audio.SetPlaybackPosition((next.Value.Entity, next.Value.Component), position);
        joined = next.Value.Entity;
        Log.Info($"Plains join {path} at {position:F3} s. Seek result {next.Value.Component.PlaybackPosition:F3} s.");
        return true;
    }

    private float PlainsGain(bool combat)
    {
        var slider = combat ? _volumeSliderCombat : _volumeSliderAmbient;
        // OpenAL caps each source at unity. Apply that cap before splitting the gain.
        var gain = MathF.Min(1f, SharedAudioSystem.VolumeToGain(slider + _musicProto!.Sound.Params.Volume));
        return combat ? gain : gain * ExploreTrim;
    }

    private void UpdatePlains(float frameTime)
    {
        if (_introGain < 1f)
        {
            // A quick reversal during the original fade-in can outlive the second source.
            var duration = _battleStream != null ? CombatMusicWindow.EnterSeconds * _combatWindow.FadeScale : _ambientMusicFadeInTime;
            _introGain = MathF.Min(1f, _introGain + frameTime / duration);
            if (_battleStream == null)
                _audio.SetGain(_ambientMusicStream, PlainsGain(false) * _introGain);
        }

        if (_battleStream == null)
            return;

        if (!TryComp<AudioComponent>(_battleStream, out var battle) || !battle.Playing ||
            (_ambientMusicStream != null && (!TryComp<AudioComponent>(_ambientMusicStream, out var ambient) || !ambient.Playing)))
        {
            // At the end of the pair resume the normal combat or biome selection.
            var combat = _lastCombatState;
            ClearPlains(false);
            _ambientMusicStream = _audio.Stop(_ambientMusicStream);
            _lastCombatState = false;
            if (combat)
                SwitchCombatMusic(true);
            else
                ReplayAmbientMusic();
            return;
        }

        if (_ambientMusicStream == null)
            return;

        _battleMix = StepPlainsMix(_battleMix, frameTime, _lastCombatState, _combatWindow.FadeScale);
        ApplyPlainsGains();

        if (_battleMix >= 1f)
        {
            FinishPlainsFade(ref _ambientMusicStream, _battleStream, "Battle");
        }
        else if (_battleMix <= 0f)
        {
            _replayAmbientMusicTimer = battle.PlaybackPosition;
            _replayAmbientMusicBool = true;
            FinishPlainsFade(ref _battleStream, _ambientMusicStream, "Explore");
        }
    }

    internal static float StepPlainsMix(float mix, float dt, bool combat, float fadeScale = 1f)
    {
        var rate = combat ? 1f / CombatMusicWindow.EnterSeconds : -1f / CombatMusicWindow.ReturnSeconds;
        return Math.Clamp(mix + dt * rate / fadeScale, 0f, 1f);
    }

    private void FinishPlainsFade(ref EntityUid? outgoing, EntityUid? incoming, string track)
    {
        // Stop() queues deletion. Stop the muted OpenAL source before the next simulation tick.
        if (TryComp<AudioComponent>(outgoing, out var old))
        {
            _audio.SetState(outgoing, AudioState.Stopped, component: old);
            old.Started = true;
            if (TryComp<AudioComponent>(incoming, out var active))
                Log.Info($"Plains {track} at {active.PlaybackPosition:F3} s, gain {active.Gain:F3}, outgoing playing {old.Playing}, gain {old.Gain:F3}.");
        }
        outgoing = _audio.Stop(outgoing);
    }

    private void ApplyPlainsGains()
    {
        var (explore, battle) = PlainsWeights(_battleMix);
        _audio.SetGain(_ambientMusicStream, PlainsGain(false) * _introGain * explore);
        _audio.SetGain(_battleStream, PlainsGain(true) * battle);
    }

    internal static (float Explore, float Battle) PlainsWeights(float mix)
    {
        if (mix <= 0f)
            return (1f, 0f);
        if (mix >= 1f)
            return (0f, 1f);

        // Both tracks change over the entire interval, with zero slope at each end.
        // Using the same curve in reverse preserves both gains on another hit.
        var blend = mix * mix * (3f - 2f * mix);
        var angle = blend * MathF.PI * 0.5f;
        var explore = MathF.Cos(angle);
        var battle = MathF.Sin(angle);

        // Compensate for shared instruments and introduce the louder percussion gradually.
        const float correlation = 0.30f;
        var norm = MathF.Sqrt(1f + 2f * correlation * explore * battle);
        return (explore / norm, battle / (norm * (2f - blend)));
    }

    private void ClearPlains(bool fade)
    {
        if (_battleStream != null)
        {
            if (fade)
                FadeOut(_battleStream);
            else
                _audio.Stop(_battleStream);
        }

        _battleStream = null;
        _battleMix = 0f;
        _introGain = 1f;
        _plains = false;
    }
}
