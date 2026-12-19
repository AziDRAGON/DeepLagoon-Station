using Content.Client.Eui;
using Content.Shared._DeepLagoon.CryptoFarm;
using Content.Shared.Eui;
using JetBrains.Annotations;

namespace Content.Client._DeepLagoon.CryptoFarm;

[UsedImplicitly]
public sealed class CryptoFarmRepairEui : BaseEui
{
    private readonly CryptoFarmVoidBoardControl _window = new();
    private bool _serverClosing;

    public CryptoFarmRepairEui()
    {
        _window.AnswerSelected += (challenge, row, digit) =>
            SendMessage(new CryptoFarmRepairAnswer(challenge, row, digit));
        _window.OnClose += () =>
        {
            if (!_serverClosing)
                SendMessage(new CloseEuiMessage());
        };
    }

    public override void Opened() => _window.OpenCentered();

    public override void Closed()
    {
        _serverClosing = true;
        _window.Close();
        _window.Dispose();
    }

    public override void HandleState(EuiStateBase state)
    {
        if (state is CryptoFarmRepairState repair)
            _window.ApplyState(repair);
    }
}
