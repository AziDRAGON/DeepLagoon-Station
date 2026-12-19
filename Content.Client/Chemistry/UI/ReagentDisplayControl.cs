using Content.Client.UserInterface.Controls;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.FixedPoint;
using Robust.Client.UserInterface;
using Robust.Shared.Prototypes;

namespace Content.Client.Chemistry.UI;

/// <summary>
/// Displays a striped reagent list with reagent color markers.
/// </summary>
public sealed partial class ReagentDisplayControl : StripedDisplayControl
{
    [Dependency] private IPrototypeManager _prototypeManager = default!;

    public bool SeparateUnits { get; set; }

    public ReagentDisplayControl()
    {
        IoCManager.InjectDependencies(this);
    }

    /// <summary>
    /// Adds a reagent row using the localized reagent name and color.
    /// </summary>
    /// <param name="reagent">The reagent to display.</param>
    /// <param name="quantity">The quantity of reagent to display.</param>
    /// <param name="trailingControls">Optional controls appended to the row.</param>
    public void AddReagent(ReagentId reagent, FixedPoint2 quantity, IEnumerable<Control>? trailingControls = null)
    {
        if (!_prototypeManager.TryIndex<ReagentPrototype>(reagent.Prototype, out var prototype))
            return;

        var unit = Loc.GetString("units-u");
        if (SeparateUnits)
        {
            var culture = IoCManager.Resolve<ILocalizationManager>().DefaultCulture;
            AddRow(prototype.LocalizedName, quantity.Double().ToString("0.##", culture),
                prototype.SubstanceColor, trailingControls, unit);
            return;
        }

        AddRow(prototype.LocalizedName, $"{quantity}{unit}", prototype.SubstanceColor, trailingControls);
    }

    /// <summary>
    /// Adds a row for a non-reagent entity.
    /// </summary>
    /// <param name="name">The name to display.</param>
    /// <param name="quantity">The quantity to display.</param>
    /// <param name="trailingControls">Optional controls appended to the row.</param>
    public void AddEntity(string name, FixedPoint2 quantity, IEnumerable<Control>? trailingControls = null)
    {
        AddRow(name, $"{quantity}{Loc.GetString("units-u")}", null, trailingControls);
    }
}
