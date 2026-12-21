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
    private const float EnterBattleSeconds = 3f;
    private const float ReturnToExploreSeconds = 4f;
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
            var duration = _battleStream != null ? EnterBattleSeconds : _ambientMusicFadeInTime;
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

        var step = frameTime / (_lastCombatState ? EnterBattleSeconds : ReturnToExploreSeconds);
        _battleMix = Math.Clamp(_battleMix + (_lastCombatState ? step : -step), 0f, 1f);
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
        // The paired master already balances the sustained notes. Leave room for the percussion.
        // Both directions use the same curve so a reversal preserves the current gains.
        var blend = SmoothPlainsStep(_battleMix / 0.55f);
        var lift = SmoothPlainsStep((_battleMix - 0.3f) / 0.7f);
        var angle = blend * MathF.PI * 0.5f;
        var explore = blend >= 1f ? 0f : MathF.Cos(angle);
        var battle = MathF.Sin(angle);

        // Compensate for shared instruments and the louder master of the combat track.
        const float correlation = 0.30f;
        const float battleHeadroomDb = 4f;
        var norm = MathF.Sqrt(1f + 2f * correlation * explore * battle);
        var battleLevel = MathF.Pow(10f, (lift - 1f) * battleHeadroomDb / 20f);
        _audio.SetGain(_ambientMusicStream, PlainsGain(false) * _introGain * explore / norm);
        _audio.SetGain(_battleStream, PlainsGain(true) * battle * battleLevel / norm);
    }

    private static float SmoothPlainsStep(float value)
    {
        var t = Math.Clamp(value, 0f, 1f);
        return t * t * (3f - 2f * t);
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
