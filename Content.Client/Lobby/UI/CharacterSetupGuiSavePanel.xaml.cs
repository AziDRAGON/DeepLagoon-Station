using System.Numerics;
using Content.Client._DeepLagoon.WebUI;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;

namespace Content.Client.Lobby.UI;

public sealed partial class CharacterSetupGuiSavePanel : CharacterAuxiliaryWindow
{
    public event Action? SaveRequested;
    public event Action? DiscardRequested;

    public CharacterSetupGuiSavePanel(TguiData? appearance = null, bool drawing = false,
        bool nativeOnly = false, bool canSave = true)
    {
        Resizable = false;
        SetSize = new Vector2(540, 250);
        canSave &= !drawing;
        if (nativeOnly)
        {
            ShowNativePrompt(drawing, canSave);
            return;
        }

        Panel.SetNativeFallback(() => ShowNativePrompt(drawing, canSave), onForcedWebFailure: true);

        Panel.OnClose += Close;
        Panel.SetState("CharacterSavePrompt", new TguiData().Object("appearance", appearance ?? new TguiData())
            .Bool("drawing", drawing).Bool("canSave", canSave).ToString());
        Panel.OnAction += (action, _) =>
        {
            if (action == "save" && canSave) SaveRequested?.Invoke();
            else if (action == "discard") DiscardRequested?.Invoke();
            else if (action == "cancel") Close();
        };
    }

    private void ShowNativePrompt(bool drawing, bool canSave)
    {
        Panel.Visible = false;
        var controls = new BoxContainer
        {
            Orientation = BoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 8,
            Margin = new Thickness(14),
        };
        controls.AddChild(new Label { Text = drawing ? "Рисунок не завершён" :
            canSave ? "Сохранить изменения?" : "Сейчас сохранить изменения нельзя." });
        var save = new Button { Text = "Сохранить", Disabled = !canSave };
        var discard = new Button { Text = "Не сохранять" };
        var cancel = new Button { Text = "Вернуться к редактированию" };
        save.OnPressed += _ => SaveRequested?.Invoke();
        discard.OnPressed += _ => DiscardRequested?.Invoke();
        cancel.OnPressed += _ => Close();
        controls.AddChild(save);
        controls.AddChild(discard);
        controls.AddChild(cancel);
        AddChild(controls);
    }
}
