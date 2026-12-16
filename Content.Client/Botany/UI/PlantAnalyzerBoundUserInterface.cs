using Content.Shared.Botany;
using JetBrains.Annotations;
using Robust.Client.UserInterface;

namespace Content.Client.Botany.UI;

/// <summary>
/// Displays the plant analyzer user interface for an entity.
/// </summary>
[UsedImplicitly]
public sealed class PlantAnalyzerBoundUserInterface(EntityUid owner, Enum uiKey) : BoundUserInterface(owner, uiKey)
{
    private PlantAnalyzerWindow? _window;

    /// <inheritdoc />
    protected override void Open()
    {
        base.Open();
        _window = this.CreateWindow<PlantAnalyzerWindow>();
        _window.Title = BotanyWindow.Capitalize(EntMan.GetComponent<MetaDataComponent>(Owner).EntityName);
        if (State is BotanyAnalyzerState state)
            _window.Update(state);
    }

    /// <inheritdoc />
    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);
        if (state is BotanyAnalyzerState botany)
            _window?.Update(botany);
    }
}
