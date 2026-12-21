using System;
using System.Collections.Generic;
using Content.Client.UserInterface.Systems.Emotes;
using Moq;
using NUnit.Framework;
using Robust.Client.Input;
using Robust.Shared.Input;
using Robust.Shared.Input.Binding;
using Key = Robust.Client.Input.Keyboard.Key;

namespace Content.Tests._DeepLagoon;

[TestFixture]
public sealed class EmoteBindTests
{
    private static Mock<IInputManager> Input(List<IKeyBinding> bindings)
    {
        var input = new Mock<IInputManager>();
        input.SetupGet(x => x.Contexts).Returns(Mock.Of<IInputContextContainer>(
            x => x.GetContext("human") == Mock.Of<IInputCmdContext>()));
        input.SetupGet(x => x.AllBindings).Returns(bindings);
        input.Setup(x => x.RegisterBinding(It.Ref<KeyBindingRegistration>.IsAny, false, false))
            .Returns(() => Mock.Of<IKeyBinding>());
        return input;
    }

    [Test]
    public void GameConflictDoesNotEraseEitherMappingAndDistinctModifiersSurviveReconnect()
    {
        var input = Input([Mock.Of<IKeyBinding>(b => b.BaseKey == Key.W)]);
        var laugh = new EmoteKey(Key.J, true, false, false);
        var clap = laugh with { Shift = true };
        string saved;
        using (var binds = new EmoteBindings(input.Object, "", _ => Assert.Fail()))
        {
            Assert.That(binds.TryAssign("Laugh", laugh));
            Assert.That(binds.TryAssign("Clap", clap));
            Assert.That(binds.TryAssign("Clap", clap with { Base = Key.W }), Is.False);
            saved = binds.Save();
        }

        using var restored = new EmoteBindings(input.Object, saved, _ => Assert.Fail());
        Assert.That(restored.TryGet("Clap", out var current) && current == clap);
        Assert.That(restored.TryGet("Laugh", out current) && current == laugh);
        restored.Clear("Laugh");
        Assert.That(restored.TryAssign("Clap", laugh));
        Assert.That(restored.Save(), Is.EqualTo("Clap=J,1"));
        input.Verify(i => i.SaveToUserData(), Times.Never);
    }

    [Test]
    public void ReassignMovesOnlyTheExactChordAndSurvivesReconnect()
    {
        var input = Input([]);
        var ctrlJ = new EmoteKey(Key.J, true, false, false);
        string saved;
        using (var binds = new EmoteBindings(input.Object, "Laugh=J,1;Boop=J,0;Clap=U,0", _ => Assert.Fail()))
        {
            Assert.That(binds.TryAssign("Clap", ctrlJ));
            Assert.That(binds.TryAssign("Clap", ctrlJ));
            Assert.That(binds.TryGet("Laugh", out _), Is.False);
            Assert.That(binds.IsActive(ctrlJ with { Base = Key.U }), Is.False);
            input.Verify(i => i.RegisterBinding(It.Ref<KeyBindingRegistration>.IsAny, false, false), Times.Exactly(2));
            saved = binds.Save();
        }

        using var restored = new EmoteBindings(input.Object, saved, _ => Assert.Fail());
        Assert.That(restored.TryGet("Clap", out var current) && current == ctrlJ);
        Assert.That(restored.TryGet("Boop", out current) && current == (ctrlJ with { Ctrl = false }));
        Assert.That(restored.TryGet("Laugh", out _), Is.False);
        Assert.That(restored.TryAssign("Laugh", ctrlJ with { Base = Key.U }));
        restored.Clear("Clap");
        Assert.That(restored.IsActive(ctrlJ with { Ctrl = false }));
    }

    [Test]
    public void ExternalCommandOrModifierBlocksTransferBeforeAnyAssignmentChanges()
    {
        var external = new List<IKeyBinding>();
        var input = Input(external);
        const string saved = "Laugh=J,1;Clap=U,0";
        var ctrlJ = new EmoteKey(Key.J, true, false, false);
        using var binds = new EmoteBindings(input.Object, saved, _ => Assert.Fail());
        foreach (var other in new[]
                 {
                     Mock.Of<IKeyBinding>(b => b.BaseKey == Key.J && b.BindingType == KeyBindingType.Command),
                     Mock.Of<IKeyBinding>(b => b.BaseKey == Key.W && b.Mod1 == Key.J),
                 })
        {
            external.Add(other);
            input.Raise(i => i.OnKeyBindingAdded += null, other);
            Assert.That(binds.TryAssign("Clap", ctrlJ), Is.False);
            Assert.That(binds.Save(), Is.EqualTo(saved));
            input.Verify(i => i.RemoveBinding(other, It.IsAny<bool>()), Times.Never);
            external.Remove(other);
            input.Raise(i => i.OnKeyBindingRemoved += null, other);
        }

        Assert.That(binds.TryAssign("Clap", ctrlJ));
        Assert.That(binds.Save(), Is.EqualTo("Clap=J,1"));
    }

    [Test]
    public void OnlyFreshExactPressDispatchesAndConflictingGameBindWins()
    {
        var external = new List<IKeyBinding>();
        var input = Input(external);
        InputCmdHandler handler = null;
        input.Setup(i => i.SetInputCommand(It.IsAny<BoundKeyFunction>(), It.IsAny<InputCmdHandler>()))
            .Callback<BoundKeyFunction, InputCmdHandler>((_, value) => handler = value);
        var sent = new List<string>();
        using var binds = new EmoteBindings(input.Object, "Laugh=J,1;Clap=J,1;Laugh=U,0", sent.Add);
        Assert.That(binds.Save(), Is.EqualTo("Laugh=J,1"));

        void Press(bool ctrl = true, bool repeat = false, bool handled = false, bool altGr = false)
        {
            var e = new KeyEventArgs(Key.J, repeat, false, ctrl, false, false, 0, altGr: altGr);
            if (handled)
                e.Handle();
            input.Raise(i => i.FirstChanceOnKeyEvent += null, e, repeat ? KeyEventType.Repeat : KeyEventType.Down);
            handler.Enabled(null);
            handler.Enabled(null);
        }

        Press(ctrl: false);
        Press(handled: true);
        Press(altGr: true);
        Press();
        Press(repeat: true);
        var console = Mock.Of<IKeyBinding>(b => b.BaseKey == Key.J && b.BindingType == KeyBindingType.Command);
        external.Add(console);
        input.Raise(i => i.OnKeyBindingAdded += null, console);
        Press();
        Assert.That(sent, Is.EqualTo(new[] { "Laugh" }));
        external.Clear();
        input.Raise(i => i.OnKeyBindingRemoved += null, console);
        Press();
        Assert.That(sent, Is.EqualTo(new[] { "Laugh", "Laugh" }));

        Assert.That(binds.TryAssign("Clap", new EmoteKey(Key.J, true, false, false)));
        Press();
        Press(repeat: true);
        Assert.That(sent, Is.EqualTo(new[] { "Laugh", "Laugh", "Clap" }));
    }

    [Test]
    public void CaptureWaitsForMatchingReleaseAndKeepsOriginalModifiers()
    {
        var capture = new EmoteKeyCapture();
        var ctrlJ = new KeyEventArgs(Key.J, false, false, true, false, false, 0);
        var released = new KeyEventArgs(Key.J, false, false, false, false, false, 0);
        var other = new KeyEventArgs(Key.Control, false, false, false, false, false, 0);
        Assert.That(capture.Read(ctrlJ, KeyEventType.Down), Is.Null);
        Assert.That(capture.Read(released, KeyEventType.Repeat), Is.Null);
        Assert.That(capture.Read(other, KeyEventType.Up), Is.Null);
        Assert.That(capture.Read(released, KeyEventType.Up), Is.EqualTo(new EmoteKey(Key.J, true, false, false)));
        Assert.That(capture.Read(released, KeyEventType.Up), Is.Null);
    }

    [Test]
    public void CancelOrRetargetDropsTheOldPressAndIgnoresAutoRepeat()
    {
        var capture = new EmoteKeyCapture();
        var j = new KeyEventArgs(Key.J, false, false, false, false, false, 0);
        var delete = new KeyEventArgs(Key.Delete, false, false, false, false, false, 0);
        Assert.That(capture.Read(j, KeyEventType.Down), Is.Null);
        capture = default;
        Assert.That(capture.Read(j, KeyEventType.Repeat), Is.Null);
        Assert.That(capture.Read(j, KeyEventType.Up), Is.Null);
        Assert.That(capture.Read(delete, KeyEventType.Down), Is.Null);
        Assert.That(capture.Read(delete, KeyEventType.Up), Is.EqualTo(new EmoteKey(Key.Delete, false, false, false)));
    }

    [TestCase("Unknown,0")]
    [TestCase("Escape,0")]
    [TestCase("Control,1")]
    [TestCase("J,8")]
    [TestCase("MouseLeft,1")]
    [TestCase("255,0")]
    [TestCase("me laughs")]
    public void InvalidSettingsAreIgnored(string serialized)
    {
        Assert.That(EmoteKey.TryParse(serialized, out _), Is.False);
    }
}
