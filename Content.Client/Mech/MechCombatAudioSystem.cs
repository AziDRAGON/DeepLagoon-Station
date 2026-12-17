
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Player;

namespace Content.Client.Mech;

public sealed class MechCombatAudioSystem : EntitySystem
{
    [Dependency] private MechCombatFeedbackSystem _feedback = default!;
    [Dependency] private SharedAudioSystem _audio = default!;

    private static readonly SoundPathSpecifier CriticalSound =
        new("/Audio/_DeepLagoon/Mecha/mech_critical_damage.ogg");

    private static readonly SoundPathSpecifier RadarSound =
        new("/Audio/_DeepLagoon/Mecha/mech_radar_contact.ogg");

    private static readonly SoundPathSpecifier ProximitySound =
        new("/Audio/_DeepLagoon/Mecha/mech_proximity_warning.ogg");

    // Reuse the existing Mono lock warning sound. Only the local pilot hears it.
    private static readonly SoundPathSpecifier TargetLockSound =
        new("/Audio/_Mono/Effects/Alerts/an_alr63_radar_lock.ogg");

    internal const float ContactWarningSeconds = 5.5f;

    public bool Critical { get; private set; }
    public bool TargetLockWarning => _targetLockDisplay > 0f;
    public bool CollisionWarning => _collisionDisplay > 0;
    public int NewContacts => _radarDisplay > 0 ? _contactCount : 0;
    public float ContactDisplayOpacity => Math.Clamp(_radarDisplay / 1.2f, 0f, 1f);

    private float _targetLockDisplay;
    private float _targetLockSoundCooldown;
    private float _criticalTimer;
    private float _radarCooldown;
    private float _collisionCooldown;
    private float _radarDisplay;
    private float _collisionDisplay;
    private int _contactCount;

    public override void Initialize()
    {
        base.Initialize();
        _feedback.Feedback += OnFeedback;
    }

    public override void Shutdown()
    {
        _feedback.Feedback -= OnFeedback;
        base.Shutdown();
    }

    private void OnFeedback(MechCombatFeedback feedback)
    {
        switch (feedback.Cue)
        {
            case MechCombatCue.CriticalHull:
                Critical = feedback.Amount > 0;
                _criticalTimer = 0;
                break;

            case MechCombatCue.TargetLock:
                _targetLockDisplay = 4f;
                if (_targetLockSoundCooldown <= 0f)
                {
                    Play(TargetLockSound, -4f);
                    _targetLockSoundCooldown = 2.5f;
                }
                break;

            case MechCombatCue.Reset:
                _targetLockDisplay = 0f;
                _targetLockSoundCooldown = 0f;
                Critical = false;
                _criticalTimer = 0;
                _radarCooldown = 0;
                _collisionCooldown = 0;
                _radarDisplay = 0;
                _collisionDisplay = 0;
                _contactCount = 0;
                break;
        }
    }

    private void Play(SoundPathSpecifier sound, float volume)
    {
        _audio.PlayGlobal(
            sound,
            Filter.Local(),
            false,
            AudioParams.Default.WithVolume(volume));
    }

    public void NotifyContacts(EntityUid mech, int count)
    {
        if (count <= 0 || !_feedback.IsActiveMech(mech))
            return;

        _contactCount = NewContacts > 0
            ? _contactCount + count
            : count;

        _radarDisplay = ContactWarningSeconds;

        if (_radarCooldown > 0)
            return;

        Play(RadarSound, -4f);
        _radarCooldown = 5f;
    }

    public void NotifyCollision(EntityUid mech)
    {
        if (!_feedback.IsActiveMech(mech))
            return;

        _collisionDisplay = 1f;

        if (_collisionCooldown > 0)
            return;

        Play(ProximitySound, -2f);
        _collisionCooldown = 6f;
    }

    public override void FrameUpdate(float frameTime)
    {
        _targetLockDisplay -= frameTime;
        _targetLockSoundCooldown -= frameTime;
        _radarCooldown -= frameTime;
        _collisionCooldown -= frameTime;
        _radarDisplay -= frameTime;
        _collisionDisplay -= frameTime;

        if (!Critical)
            return;

        _criticalTimer -= frameTime;

        if (_criticalTimer > 0)
            return;

        Play(CriticalSound, -8f);
        _criticalTimer = 10f;
    }
}
