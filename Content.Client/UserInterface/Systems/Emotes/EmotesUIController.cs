using System.Linq;
using Content.Client._DeepLagoon.WebUI;
using Content.Client.Chat.UI;
using Content.Client.Gameplay;
using Content.Client.UserInterface.Controls;
using Content.Client.UserInterface.Systems.Chat;
using Content.Shared.Chat;
using Content.Shared.Chat.Prototypes;
using Content.Shared.Input;
using JetBrains.Annotations;
using Robust.Client.Graphics;
using Robust.Client.Input;
using Robust.Client.Player;
using Robust.Client.UserInterface.Controllers;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Configuration;
using Robust.Shared.Input.Binding;
using Robust.Shared.Prototypes;

namespace Content.Client.UserInterface.Systems.Emotes;

[UsedImplicitly]
public sealed partial class EmotesUIController : UIController, IOnStateChanged<GameplayState>
{
    [Dependency] private IEntityManager _entityManager = default!;
    [Dependency] private IClyde _displayManager = default!;
    [Dependency] private IInputManager _inputManager = default!;
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private IConfigurationManager _config = default!;

    private MenuButton? EmotesButton => UIManager.GetActiveUIWidgetOrNull<MenuBar.Widgets.GameTopMenuBar>()?.EmotesButton;
    private EmotesMenu? _menu;
    private EmoteBindings? _binds;

    private void CloseEmoteMenu(EntityUid uid)
    {
        _menu?.Close();
    }

    internal string? BindingLabel(string id)
    {
        if (_binds == null || !_binds.TryGet(id, out var key))
            return null;

        var label = key.Label(_inputManager);
        if (!_binds.IsActive(key))
            label = Loc.GetString("dl-emote-bind-paused", ("key", label));
        return label;
    }

    internal bool TryApplyBinding(EmotesMenu menu, string id, EmoteKey? key)
    {
        if (_menu != menu || _binds is not { } binds || _player.LocalEntity == null)
            return true;

        if (key == null)
            binds.Clear(id);
        else if (!_entityManager.System<EmoteShortcutSystem>().CanPlay(id))
            return true;
        else if (!binds.TryAssign(id, key.Value))
            return false;

        _config.SetCVar(EmoteBindCVars.Bindings, binds.Save());
        _config.SaveToFile();
        return true;
    }

    private void PlayBinding(string id)
    {
        if (_menu?.IsBinding == true || UIManager.KeyboardFocused != null ||
            UIManager.GetUIController<ChatUIController>().Chats.Any(box => box.ComposerOpen))
            return;

        _entityManager.System<EmoteShortcutSystem>().TryPlay(id, fromKey: true);
    }

    public void OnStateEntered(GameplayState state)
    {
        _binds = new EmoteBindings(_inputManager, _config.GetCVar(EmoteBindCVars.Bindings), PlayBinding);
        _player.LocalPlayerDetached += CloseEmoteMenu;
        CommandBinds.Builder
            .Bind(ContentKeyFunctions.OpenEmotesMenu,
                InputCmdHandler.FromDelegate(_ => ToggleEmotesMenu(false)))
            .Register<EmotesUIController>();
    }

    public void OnStateExited(GameplayState state)
    {
        _player.LocalPlayerDetached -= CloseEmoteMenu;
        _menu?.Close();
        _binds?.Dispose();
        _binds = null;
        CommandBinds.Unregister<EmotesUIController>();
    }

    private void ToggleEmotesMenu(bool centered)
    {
        if (_menu?.IsBinding == true)
            return;

        if (_menu == null)
        {
            // setup window
            _menu = UIManager.CreateWindow<EmotesMenu>();
            _menu.OnClose += OnWindowClosed;
            _menu.OnOpen += OnWindowOpen;
            _menu.OnPlayEmote += OnPlayEmote;

            if (EmotesButton != null)
                EmotesButton.SetClickPressed(true);

            if (centered)
            {
                _menu.OpenCentered();
            }
            else
            {
                // Open the menu, centered on the mouse
                var vpSize = _displayManager.ScreenSize;
                _menu.OpenCenteredAt(_inputManager.MouseScreenPosition.Position / vpSize);
            }
        }
        else
        {
            _menu.OnClose -= OnWindowClosed;
            _menu.OnOpen -= OnWindowOpen;
            _menu.OnPlayEmote -= OnPlayEmote;

            if (EmotesButton != null)
                EmotesButton.SetClickPressed(false);

            CloseMenu();
        }
    }

    public void UnloadButton()
    {
        if (EmotesButton == null)
            return;

        EmotesButton.OnPressed -= ActionButtonPressed;
    }

    public void LoadButton()
    {
        if (EmotesButton == null)
            return;

        EmotesButton.OnPressed += ActionButtonPressed;
    }

    private void ActionButtonPressed(BaseButton.ButtonEventArgs args)
    {
        ToggleEmotesMenu(true);
    }

    private void OnWindowClosed()
    {
        if (EmotesButton != null)
            EmotesButton.Pressed = false;

        CloseMenu();
    }

    private void OnWindowOpen()
    {
        if (EmotesButton != null)
            EmotesButton.Pressed = true;
    }

    private void CloseMenu()
    {
        if (_menu == null)
            return;

        _menu.Dispose();
        _menu = null;
    }

    private void OnPlayEmote(ProtoId<EmotePrototype> protoId)
    {
        _entityManager.RaisePredictiveEvent(new PlayEmoteMessage(protoId));
    }
}
