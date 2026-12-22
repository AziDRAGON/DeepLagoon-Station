using Content.Client._DeepLagoon.WebUI;
using NUnit.Framework;

namespace Content.Tests.Client;

[TestFixture]
public sealed class CharacterEditorFallbackTests
{
    [TestCase(false, false, false, true)]
    [TestCase(true, false, true, false)]
    [TestCase(true, true, false, false)]
    [TestCase(true, true, true, true)]
    public void ForcedPanelsUseNativeOnlyOnOptedInFailure(bool forceTgui, bool webFailed, bool optedIn, bool expected)
    {
        Assert.That(TguiPanel.AllowsNativeSwitch(forceTgui, webFailed, optedIn), Is.EqualTo(expected));
    }
}
