using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Content.Server.Administration.Managers;
using Content.Shared.Database;
using Moq;
using NUnit.Framework;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Player;

namespace Content.Tests.Server;

[TestFixture]
public sealed class RemoteCommandGuardTest
{
    private const string ExpectedReason = "Автоматическая защита. Попытка выполнить 10 и более explain. Предположительная попытка положить сервер.";

    // These strings only go to the filter. No console command is executed.
    private static string Words(int count) => string.Join(" ", Enumerable.Repeat("explain", count));

    private static ICommonSession Session(NetUserId id, params ImmutableArray<byte>[] hwids)
    {
        var channel = new Mock<INetChannel>();
        channel.SetupGet(c => c.UserData).Returns(new NetUserData(id, "TestPlayer")
        {
            ModernHWIds = hwids.ToImmutableArray(),
        });
        channel.SetupGet(c => c.IsConnected).Returns(true);
        var session = new Mock<ICommonSession>();
        session.SetupGet(s => s.UserId).Returns(id);
        session.SetupGet(s => s.Name).Returns("TestPlayer");
        session.SetupGet(s => s.Channel).Returns(channel.Object);
        return session.Object;
    }

    [Test]
    public void OrdinaryCommandsChatAndSeparateSubmissionsAreAllowed()
    {
        var guard = new RemoteCommandGuard();
        var session = Session(new NetUserId(Guid.NewGuid()));
        var bans = new Mock<IBanManager>();
        var log = Mock.Of<ISawmill>();
        foreach (var command in new[]
                 {
                     "", "help", Words(9), Words(9) + " other explain", Words(10) + "ed",
                     Words(10) + ".", "pre" + Words(10), "\"" + Words(10) + "\"",
                     "say " + Words(10), "ooc " + Words(10), "looc " + Words(10),
                     "sudo " + Words(10), "help " + Words(10),
                 }.Concat(Enumerable.Repeat("explain", 12)))
        {
            Assert.That(guard.Allow(session, command, bans.Object, log), Is.True, command);
        }
        bans.VerifyNoOtherCalls();
    }

    [Test]
    public void AutocompleteOnlyClassifiesThePrefix()
    {
        var admin = new AdminManager();
        Assert.That(admin.GetCompletionWarningCode(Words(9)), Is.Null);
        Assert.That(admin.GetCompletionWarningCode(Words(10)), Is.EqualTo("repeated_explain"));
        Assert.That(admin.GetCompletionWarningCode("  ExPlAiN\t" + Words(10)), Is.EqualTo("repeated_explain"));
        Assert.That(admin.GetCompletionWarningCode("say " + Words(10)), Is.Null);
        Assert.That(admin.GetCompletionWarningCode(Words(10) + "ed"), Is.Null);
    }

    [TestCase(10, false)]
    [TestCase(10, true)]
    [TestCase(11, true)]
    public void OnePermanentBanForAccountAndPreferredAvailableDevice(int count, bool withDevice)
    {
        var id = new NetUserId(Guid.NewGuid());
        var hwid = ImmutableArray.Create<byte>(1, 2, 3);
        var session = withDevice ? Session(id, hwid, ImmutableArray.Create<byte>(4)) : Session(id);
        var guard = new RemoteCommandGuard();
        var bans = new Mock<IBanManager>();
        var log = Mock.Of<ISawmill>();
        var command = withDevice
            ? " \t" + string.Join("\t \r\n", Enumerable.Repeat("ExPlAiN", count)) + " help"
            : Words(count);
        Assert.That(guard.Allow(session, command, bans.Object, log), Is.False);
        Assert.That(guard.Allow(session, command, bans.Object, log), Is.False);
        bans.Verify(b => b.CreateServerBanAsync(id, "TestPlayer", null, null,
            It.Is<ImmutableTypedHwid>(h => withDevice
                ? h != null && h.Type == HwidType.Modern && h.Hwid.SequenceEqual(hwid)
                : h == null), 0, NoteSeverity.High, ExpectedReason), Times.Once);
        bans.VerifyNoOtherCalls();
        Mock.Get(session.Channel).Verify(c => c.Disconnect(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public void ReconnectDuringWriteDoesNotDuplicateBanOrAffectOtherPlayers()
    {
        var id = new NetUserId(Guid.NewGuid());
        var guard = new RemoteCommandGuard();
        var bans = new Mock<IBanManager>();
        var log = Mock.Of<ISawmill>();
        var pending = new TaskCompletionSource();
        bans.Setup(b => b.CreateServerBanAsync(id, "TestPlayer", null, null, null, 0,
            NoteSeverity.High, ExpectedReason)).Returns(pending.Task);
        var first = Session(id);
        Assert.That(guard.Allow(first, Words(10), bans.Object, log), Is.False);
        Assert.That(guard.Allow(Session(id), Words(10), bans.Object, log), Is.False);
        Assert.That(bans.Invocations, Has.Count.EqualTo(1));
        Assert.That(guard.Allow(Session(new NetUserId(Guid.NewGuid())), Words(10), bans.Object, log), Is.False);
        Assert.That(bans.Invocations, Has.Count.EqualTo(2));
        pending.SetResult();
    }

    [Test]
    public void FailedBanStillRejectsCommandAndDisconnectsSender()
    {
        var id = new NetUserId(Guid.NewGuid());
        var session = Session(id);
        var guard = new RemoteCommandGuard();
        var bans = new Mock<IBanManager>();
        bans.Setup(b => b.CreateServerBanAsync(id, "TestPlayer", null, null, null, 0,
            NoteSeverity.High, ExpectedReason)).ThrowsAsync(new InvalidOperationException());
        Assert.That(guard.Allow(session, Words(10), bans.Object, Mock.Of<ISawmill>()), Is.False);
        Mock.Get(session.Channel).Verify(c => c.Disconnect(ExpectedReason), Times.Once);
    }
}
