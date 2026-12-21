namespace Content.Client.Audio;

/// <summary>First hit starts the delay. Later hits extend only the end of combat.</summary>
internal struct CombatMusicWindow
{
    internal const float EnterSeconds = 3f;
    internal const float ReturnSeconds = 4f;

    // Keep the same speed through the return, even after the timer has expired.
    private float _fadeScale;
    public readonly float FadeScale => _fadeScale > 0 ? _fadeScale : 1f;

    private bool _pending;
    private float _sinceFirst;
    private float _sinceLast;

    public void Hit()
    {
        if (!_pending)
            _sinceFirst = 0;
        _pending = true;
        _sinceLast = 0;
    }

    public bool? Advance(float dt, float delay, float silence, bool playing, bool returning = false,
        float fadeDuration = ReturnSeconds, float enterDuration = EnterSeconds)
    {
        if (!_pending)
            return null;

        _sinceFirst += dt;
        _sinceLast += dt;
        var remaining = silence - _sinceLast;
        if (remaining <= 0)
        {
            _pending = false;
            return playing ? false : null;
        }

        if (!playing)
        {
            // A new hit during the return reverses the mix immediately.
            if (!returning && _sinceFirst < delay)
                return null;

            // Both fades must fit before the deadline. The entry uses this frame too.
            _fadeScale = MathF.Min(1f, (remaining + dt) / (enterDuration + fadeDuration));
            return true;
        }

        if (remaining > fadeDuration * FadeScale)
            return null;

        _pending = false;
        return false;
    }
}
