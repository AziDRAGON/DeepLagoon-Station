using Content.Server.EUI;
using Content.Shared._DeepLagoon.CryptoFarm;
using Content.Shared.Eui;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.Server._DeepLagoon.CryptoFarm;

public sealed class CryptoFarmRepairEui : BaseEui
{
    public const int TaskCount = 6;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);
    private readonly IGameTiming _timing;
    private TimeSpan _expiresAt;
    private readonly CryptoFarmSystem _system;
    private readonly EntityUid _farm;
    private readonly CryptoFarmComponent _component;
    private readonly IRobustRandom _random;
    public EntityUid Repairer { get; }
    private Guid _challenge;
    private string[] _tasks = Array.Empty<string>();
    private readonly int[] _answers = new int[TaskCount];
    private int _step;
    private bool _failed;

    public CryptoFarmRepairEui(CryptoFarmSystem system, EntityUid farm, CryptoFarmComponent component,
        EntityUid repairer, IRobustRandom random, IGameTiming timing)
    {
        _system = system;
        _farm = farm;
        _component = component;
        Repairer = repairer;
        _random = random;
        _timing = timing;
        Generate(false);
    }

    private void Generate(bool failed)
    {
        _challenge = Guid.NewGuid();
        _step = 0;
        _failed = failed;
        _tasks = new string[TaskCount];
        for (var i = 0; i < TaskCount; i++)
        {
            var a = _random.Next(10);
            var b = _random.Next(10);
            var add = _random.Prob(0.5f);
            _tasks[i] = $"MOD(|{a} {(add ? "+" : "-")} {b}|)";
            _answers[i] = CalculateAnswer(a, b, add);
        }
    }

    public static int CalculateAnswer(int a, int b, bool add) => Math.Abs(add ? a + b : a - b) % 10;
    public bool Valid() => !IsShutDown && _timing.RealTime < _expiresAt &&
        _system.CanRepair(_farm, _component, Repairer, Player);

    public override void Opened()
    {
        _expiresAt = _timing.RealTime + IdleTimeout;
        StateDirty();
    }

    public override void Closed() => _system.EndRepair(_farm, this);
    public override EuiStateBase GetNewState() => new CryptoFarmRepairState
    {
        Challenge = _challenge, Tasks = _tasks, Step = _step, Failed = _failed,
    };

    public override void HandleMessage(EuiMessageBase msg)
    {
        if (msg is not CryptoFarmRepairAnswer answer) { base.HandleMessage(msg); return; }
        if (!Valid()) { Close(); return; }
        if (answer.Challenge != _challenge || answer.Step != _step || _step >= TaskCount || answer.Answer is < 0 or > 9)
            return;
        _expiresAt = _timing.RealTime + IdleTimeout;
        if (answer.Answer != _answers[_step])
        {
            Generate(true);
            StateDirty();
            return;
        }
        _step++;
        _failed = false;
        if (_step == TaskCount)
        {
            _system.FinishRepair(_farm, _component, Repairer, this);
            Close();
            return;
        }
        StateDirty();
    }
}
