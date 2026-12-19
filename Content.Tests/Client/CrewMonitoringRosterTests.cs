using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.Client.Medical.CrewMonitoring;
using Content.Shared.Medical.SuitSensor;
using NUnit.Framework;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.UnitTesting;

namespace Content.Tests.Client;

[TestFixture]
public sealed class CrewMonitoringRosterTests
{
    private static SuitSensorStatus Unknown(int id) =>
        new(new NetEntity(id), "Н/Д", "Н/Д", "JobIconNoId", new List<string>(), "Шаттл")
        {
            IsAlive = true,
            TotalDamage = 0,
            TotalDamageThreshold = 100,
            Coordinates = new NetCoordinates(new NetEntity(50), id, 1),
        };

    [Test]
    public void CollapseAndExpandKeepDistinctSignalsAndCoordinates()
    {
        var roster = new CrewMonitoringRoster();
        var sensors = new List<SuitSensorStatus> { Unknown(1), Unknown(2) };
        var coords = sensors[1].Coordinates;
        roster.Update(sensors, "Н/Д", "Н/Д");
        Assert.That(roster.VisibleRows(false, ""), Is.EqualTo(sensors));
        Assert.That(roster.GroupCount, Is.EqualTo(2));
        Assert.That(roster.VisibleRows(true, ""), Is.Empty);
        Assert.That(roster.IsGrouped(new NetEntity(2)), Is.True);
        Assert.That(sensors.Count, Is.EqualTo(2));
        Assert.That(sensors[1].Coordinates, Is.EqualTo(coords));
        Assert.That(roster.VisibleRows(false, ""), Is.EqualTo(sensors));
    }

    [Test]
    public void ConflictingReportsForOneTransmitterNeverHideDistress()
    {
        var roster = new CrewMonitoringRoster();
        var injured = Unknown(1);
        injured.TotalDamage = 120;
        roster.Update(new List<SuitSensorStatus> { Unknown(1), injured }, "Н/Д", "Н/Д");
        Assert.That(roster.VisibleRows(true, "").Single(), Is.SameAs(injured));
    }

    [TestCase(false, 0, 100)]
    [TestCase(true, 1, 100)]
    [TestCase(true, 100, 100)]
    [TestCase(true, 150, 100)]
    [TestCase(true, null, null)]
    [TestCase(true, null, 100)]
    [TestCase(true, 0, null)]
    [TestCase(true, 0, 0)]
    [TestCase(true, 0, -1)]
    public void NeverCollapseCasualtiesOrUncertainVitals(bool alive, int? damage, int? threshold)
    {
        var sensor = Unknown(1);
        sensor.IsAlive = alive;
        sensor.TotalDamage = damage;
        sensor.TotalDamageThreshold = threshold;
        var roster = new CrewMonitoringRoster();
        roster.Update(new List<SuitSensorStatus> { sensor }, "Н/Д", "Н/Д");
        Assert.That(roster.VisibleRows(true, "").Single(), Is.SameAs(sensor));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void MercenaryOnlyAppearsUnderPmcRegardlessOfDepartmentOrder(bool pmcFirst)
    {
        const string pmc = "Private Military Contractors";
        const string civilian = "Civilian";
        var mercenary = Unknown(1);
        mercenary.JobIcon = "JobIconMercenary";
        mercenary.Job = "Mercenary";
        mercenary.TotalDamage = 120;
        mercenary.JobDepartments.Add(pmcFirst ? pmc : civilian);
        mercenary.JobDepartments.Add(pmcFirst ? civilian : pmc);
        var original = mercenary.JobDepartments.ToArray();
        var other = Unknown(2);
        other.JobDepartments.Add(civilian);
        var roster = new CrewMonitoringRoster();
        roster.Update(new List<SuitSensorStatus> { mercenary, other }, "Unknown", "No job");

        var groups = CrewMonitoringRoster.GroupByDepartment(roster.VisibleRows(true, "merc"), pmc, out var unassigned);
        Assert.That(groups.Keys.Single(), Is.EqualTo(pmc));
        Assert.That(groups[pmc].Single(), Is.SameAs(mercenary));
        Assert.That(unassigned, Is.Empty);

        groups = CrewMonitoringRoster.GroupByDepartment(roster.VisibleRows(false, ""), pmc, out _);
        Assert.That(groups[civilian].Single(), Is.SameAs(other));
        Assert.That(groups[pmc].Single(), Is.SameAs(mercenary));
        Assert.That(mercenary.JobDepartments, Is.EqualTo(original));
    }

    [Test]
    public void PartialIdentificationAndSearchSurviveCollapse()
    {
        var sensors = Enumerable.Range(1, 5).Select(Unknown).ToList();
        sensors[1].Name = "Семён";
        sensors[2].Job = "Медик";
        sensors[3].JobDepartments.Add("Снабжение");
        sensors[4].JobIcon = "JobIconAssistant";
        var roster = new CrewMonitoringRoster();
        roster.Update(sensors, "Н/Д", "Н/Д");
        Assert.That(roster.VisibleRows(true, ""), Is.EquivalentTo(sensors.Skip(1)));
        Assert.That(roster.VisibleRows(true, "семен").Single(), Is.SameAs(sensors[1]));
        Assert.That(roster.VisibleRows(true, "МЕД").Single(), Is.SameAs(sensors[2]));
        Assert.That(roster.VisibleRows(true, "н/д"), Does.Contain(sensors[0]));
        Assert.That(roster.VisibleRows(true, ""), Does.Not.Contain(sensors[0]));
        Assert.That(roster.MatchesSearch(sensors[0].SuitSensorUid, "мед"), Is.False);
    }

    [Test]
    public void RefreshReclassifiesSameSensorAndForgetsRemovedRows()
    {
        var roster = new CrewMonitoringRoster();
        var sensors = new List<SuitSensorStatus> { Unknown(1), Unknown(2) };
        roster.Update(sensors, "Н/Д", "Н/Д");
        roster.Update(sensors, "Н/Д", "Н/Д");
        Assert.That(roster.GroupCount, Is.EqualTo(2));
        sensors.RemoveAt(1);
        sensors[0].TotalDamage = 120;
        roster.Update(sensors, "Н/Д", "Н/Д");
        Assert.That(roster.GroupCount, Is.Zero);
        Assert.That(roster.VisibleRows(true, ""), Is.EqualTo(sensors));
        sensors.Clear();
        roster.Update(sensors, "Н/Д", "Н/Д");
        Assert.That(roster.VisibleRows(false, ""), Is.Empty);
    }
}

[TestFixture]
public sealed class CrewMonitoringScrollTests : RobustUnitTest
{
    public override UnitTestProject Project => UnitTestProject.Client;

    [OneTimeSetUp]
    public void InitializeUi() => IoCManager.Resolve<IUserInterfaceManager>().InitializeTesting();

    [Test]
    public void ExpandedRowsWaitForLayoutAndUseActualPosition()
    {
        var ui = IoCManager.Resolve<IUserInterfaceManager>();
        var table = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Vertical, SeparationOverride = 12 };
        using var scroll = new ScrollContainer { HScrollEnabled = false, Children = { table } };
        ui.RootControl.AddChild(scroll);
        var viewport = UIBox2.FromDimensions(Vector2.Zero, new Vector2(260, 100));
        scroll.Measure(viewport.Size);
        scroll.Arrange(viewport);

        var selected = new CrewMonitoringButton { SuitSensorUid = new NetEntity(7), MinHeight = 24 };
        selected.Label.Visible = false;
        table.AddChild(new Control { MinHeight = 260 });
        table.AddChild(selected);
        table.AddChild(new Control { MinHeight = 150 });
        Assert.That(selected.IsInsideTree, Is.True);
        Assert.That(CrewMonitoringWindow.TryScrollToFocus(scroll, table, selected.SuitSensorUid), Is.False);
        Assert.That(scroll.VScrollTarget, Is.Zero);

        // The empty pass hides the scrollbars during Arrange, invalidating Measure only.
        // Run both layout phases explicitly for the unchanged viewport in this UI fixture.
        scroll.InvalidateMeasure();
        scroll.Measure(viewport.Size);
        scroll.InvalidateArrange();
        scroll.Arrange(viewport);
        Assert.That(selected.IsArrangeValid, Is.True);
        Assert.That(selected.Position.Y, Is.GreaterThan(260));
        Assert.That(CrewMonitoringWindow.TryScrollToFocus(scroll, table, selected.SuitSensorUid), Is.True);
        Assert.That(scroll.VScrollTarget, Is.EqualTo(selected.Position.Y));

        // The user changed the search before the next focus request could complete.
        scroll.VScrollTarget = 30;
        Assert.That(CrewMonitoringWindow.TryScrollToFocus(scroll, table, new NetEntity(8)), Is.True);
        Assert.That(scroll.VScrollTarget, Is.EqualTo(30));
    }
}
