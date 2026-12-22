using Content.Shared.Paper;
using NUnit.Framework;
using static Content.Shared.Paper.PaperComponent;

namespace Content.Tests.Shared;

[TestFixture]
public sealed class PaperStateTests
{
    [TestCase(16)]
    [TestCase(6000)]
    [TestCase(6001)]
    [TestCase(20000)]
    [TestCase(20001)]
    [TestCase(40000)]
    public void TextOnlyGoesToReaders(int length)
    {
        var paper = new PaperComponent
        {
            Content = new string('Я', length - 3) + "\n\nЮ",
            Mode = PaperAction.Write,
            StampedBy = [new StampDisplayInfo { StampedName = "Печать" }],
            StampState = "stamp",
            EditingDisabled = true,
        };
        var observer = new PaperComponentState(paper, false);
        var reader = new PaperComponentState(paper, true);

        Assert.That(paper.SessionSpecific, Is.True);
        Assert.That(observer.Text, Is.Null);
        Assert.That(observer.Mode, Is.EqualTo(PaperAction.Read));
        Assert.That(observer.StampedBy, Is.EqualTo(paper.StampedBy));
        Assert.That(observer.StampState, Is.EqualTo(paper.StampState));
        Assert.That(observer.EditingDisabled, Is.True);
        Assert.That(reader.Text, Is.EqualTo(paper.Content));
        Assert.That(reader.Mode, Is.EqualTo(PaperAction.Write));
    }

    [Test]
    public void BlankAndUnopenedWrittenSheetsRemainDistinct()
    {
        var paper = new PaperComponent();
        Assert.That(new PaperComponentState(paper, false).Text, Is.Empty);
        paper.ContentHidden = true;
        Assert.That(paper.HasContent, Is.True);
        Assert.That(new PaperComponentState(paper, true).Text, Is.Null);
    }
}
