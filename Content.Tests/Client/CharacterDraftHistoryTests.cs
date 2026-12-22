using System.Numerics;
using Content.Client._DeepLagoon.Tattoos;
using Content.Client._DeepLagoon.WebUI;
using Content.Client.Lobby.UI;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared._DeepLagoon.Tattoos;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using NUnit.Framework;

namespace Content.Tests.Client;

[TestFixture]
public sealed class CharacterDraftHistoryTests
{
    [Test]
    public void EquipmentEditsAloneAreRecordedAndReversible()
    {
        var history = new CharacterDraftHistory();
        var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human");
        var role = new RoleLoadout("JobEngineer");
        role.Customizations["hat"] = new() { Name = "Hat" };
        role.SelectedLoadouts["head"] = [new() { Prototype = "hat", Customization = new() { Name = "Hat" } }];
        profile.SetLoadout(role);
        history.Start(profile, new());
        Assert.That(history.Record(CharacterDraftHistory.CopyProfile(profile), new()), Is.False);
        role.Customizations["hat"].Name = "Cap";
        Assert.That(history.Record(profile, new()), Is.True);
        role.SelectedLoadouts["head"][0].Customization!.Name = "Beret";
        Assert.That(history.Record(profile, new()), Is.True);
        role.UnequippedSlots.Add("head");
        Assert.That(history.Record(profile, new()), Is.True);
        Assert.That(history.Move(false, true)!.Profile.Loadouts["JobEngineer"].UnequippedSlots, Is.Empty);
        Assert.That(history.Move(false, true)!.Profile.Loadouts["JobEngineer"].SelectedLoadouts["head"][0].Customization!.Name, Is.EqualTo("Hat"));
        Assert.That(CharacterDraftHistory.SameProfile(history.Original!, history.Move(false, true)!.Profile), Is.True);
    }

    [Test]
    public void UndoRestoresIndependentLoadoutsAndSwitchDropsHistory()
    {
        var history = new CharacterDraftHistory();
        var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human").WithName("Мира Вейл");
        var role = new RoleLoadout("JobEngineer");
        role.Points = 12;
        role.Customizations["hat"] = new PersonalLoadoutCustomization { Color = "#FF00FF" };
        role.UnequippedSlots.Add("head");
        role.HandAssignments["tool"] = "left";
        role.BackpackLayout["tool"] = new(false, 1, 2, 0, "backpack");
        profile.SetLoadout(role);
        history.Start(profile, new() { "Wings" });
        Assert.That(CharacterDraftHistory.SameProfile(history.Original!, profile), Is.True);
        role.UnequippedSlots.Clear();
        role.HandAssignments["tool"] = "right";
        role.BackpackLayout["tool"] = new(false, 2, 1, 90, "box");
        role.Customizations["hat"].Color = "#FFFFFF";
        Assert.That(CharacterDraftHistory.SameProfile(history.Original!, profile), Is.False);
        var edited = profile.WithName("Лилия Север");
        Assert.That(history.Record(edited, new()), Is.True);
        Assert.That(history.Record(edited, new()), Is.False);
        var original = history.Move(false, true)!;
        Assert.That(original.Profile.Name, Is.EqualTo("Мира Вейл"));
        Assert.That(original.Combined, Does.Contain("Wings"));
        Assert.That(original.Profile.Loadouts["JobEngineer"].UnequippedSlots, Does.Contain("head"));
        Assert.That(original.Profile.Loadouts["JobEngineer"].Points, Is.EqualTo(12));
        Assert.That(original.Profile.Loadouts["JobEngineer"].Customizations["hat"].Color, Is.EqualTo("#FF00FF"));
        original.Profile.Loadouts["JobEngineer"].UnequippedSlots.Clear();
        Assert.That(original.Profile.Loadouts["JobEngineer"].HandAssignments["tool"], Is.EqualTo("left"));
        Assert.That(original.Profile.Loadouts["JobEngineer"].BackpackLayout["tool"],
            Is.EqualTo(new BackpackItemPlacement(false, 1, 2, 0, "backpack")));
        var restored = history.Move(true, true)!.Profile;
        Assert.That(restored.Name, Is.EqualTo("Лилия Север"));
        Assert.That(restored.Loadouts["JobEngineer"].HandAssignments["tool"], Is.EqualTo("right"));
        Assert.That(restored.Loadouts["JobEngineer"].BackpackLayout["tool"],
            Is.EqualTo(new BackpackItemPlacement(false, 2, 1, 90, "box")));
        Assert.That(history.Move(false, true)!.Profile.Loadouts["JobEngineer"].UnequippedSlots, Does.Contain("head"));
        history.Start(edited, new());
        Assert.That(history.CanMove(false, true) || history.CanMove(true, true), Is.False);
        history.Start(null, new());
        Assert.That(history.Original, Is.Null);
    }

    private static PlayerPreferences Preferences(HumanoidCharacterProfile saved, int selected = 2) =>
        new([new(2, saved)], selected, default);

    [Test]
    public void TransferPreservesDraftAndUpdatesBothDirectionsOfHistory()
    {
        var history = new CharacterDraftHistory();
        var saved = HumanoidCharacterProfile.DefaultWithSpecies("Human").WithName("Мира").WithBankBalance(75000);
        saved.SetLoadout(new RoleLoadout("JobEngineer") { Points = 12 });
        history.Start(saved, new());
        var edited = saved.WithName("Ирина");
        history.Record(edited, new());
        var transfer = CharacterDraftHistory.CopyProfile(saved).WithBankBalance(76000);
        Assert.That(history.TryRefreshServerFields(2, Preferences(transfer), edited, out var updated), Is.True);
        Assert.That(updated.Name, Is.EqualTo("Ирина"));
        Assert.That(updated.BankBalance, Is.EqualTo(76000));
        Assert.That(CharacterDraftHistory.SameEditableFields(edited, updated), Is.True);
        Assert.That(CharacterDraftHistory.SameEditableFields(saved, updated), Is.False);
        Assert.That(history.Record(updated, new()), Is.False);
        var undo = history.Move(false, true)!.Profile;
        Assert.That(CharacterDraftHistory.SameProfile(undo, transfer), Is.True);
        Assert.That(history.Move(false, true), Is.Null);
        var second = transfer.WithBankBalance(74000);
        Assert.That(history.TryRefreshServerFields(2, Preferences(second), undo, out _), Is.True);
        var redo = history.Move(true, true)!.Profile;
        Assert.That(redo.Name, Is.EqualTo("Ирина"));
        Assert.That(redo.BankBalance, Is.EqualTo(74000));
        Assert.That(history.Original!.BankBalance, Is.EqualTo(74000));
        Assert.That(saved.BankBalance, Is.EqualTo(75000));
    }

    [Test]
    public void FirstPortraitUploadAfterRenameIsNotUndoable()
    {
        var history = new CharacterDraftHistory();
        var saved = HumanoidCharacterProfile.DefaultWithSpecies("Human").WithName("Мира");
        var preferences = Preferences(saved);
        var edited = CharacterDraftHistory.CopyProfile(saved).WithName("Ирина");
        history.Start(saved, new(), saved);
        history.Record(edited, new());
        // HeadshotSystem updates the saved object in place before invoking the callback.
        saved.HeadshotId = "portrait";
        Assert.That(history.TryRefreshServerFields(2, preferences, edited, out var updated), Is.True);
        Assert.That(updated.HeadshotId, Is.EqualTo("portrait"));
        Assert.That(history.Record(updated, new()), Is.False);
        var undo = history.Move(false, true)!.Profile;
        Assert.That(CharacterDraftHistory.SameProfile(undo, saved), Is.True);
        Assert.That(history.Move(false, true), Is.Null);
        var redo = history.Move(true, true)!.Profile;
        Assert.That(redo.Name, Is.EqualTo("Ирина"));
        Assert.That(redo.HeadshotId, Is.EqualTo("portrait"));
        var committed = CharacterDraftHistory.WithServerFields(redo, saved);
        history.Start(null, new());
        history.Start(CharacterDraftHistory.CopyProfile(committed), new(), committed);
        Assert.That(history.Original!.HeadshotId, Is.EqualTo("portrait"));
        Assert.That(history.Original.Name, Is.EqualTo("Ирина"));
        Assert.That(history.Move(false, true), Is.Null);
    }

    [Test]
    public void DoNotMergeMissingSwitchedOrReplacedCharacters()
    {
        var history = new CharacterDraftHistory();
        var saved = HumanoidCharacterProfile.DefaultWithSpecies("Human").WithName("Мира");
        history.Start(saved, new());
        var edited = saved.WithName("Ирина");
        history.Record(edited, new());
        Assert.That(history.TryRefreshServerFields(2, null, edited, out _), Is.False);
        Assert.That(history.TryRefreshServerFields(2, new PlayerPreferences([], 2, default), edited, out _), Is.False);
        Assert.That(history.TryRefreshServerFields(1, Preferences(saved), edited, out _), Is.False);
        Assert.That(history.TryRefreshServerFields(2, Preferences(edited), edited, out _), Is.False);
        Assert.That(history.Move(false, true)!.Profile.Name, Is.EqualTo("Мира"));
    }

    [Test]
    public void ComparisonFitsBothDollsAtTheSameScale()
    {
        var smaller = new Vector2(32, 32);
        var wider = new Vector2(38.4f, 32);
        var area = new Vector2(192, 300);
        var scale = TguiEditorHost.ComparisonScale(area, smaller, wider);
        Assert.That(scale, Is.EqualTo(5f).Within(.001f));
        Assert.That(TguiEditorHost.ComparisonScale(area, wider, smaller), Is.EqualTo(scale));
        Assert.That(TguiEditorHost.ComparisonScale(new(240, 160), smaller, new(40, 64)), Is.EqualTo(2.5f));
    }

    [Test]
    public void RecheckEquipmentWhenEligibilityOrSelectionChanges()
    {
        var current = new HumanoidCharacterProfile().WithAge(25);
        var role = new RoleLoadout("JobEngineer") { Points = 12 };
        role.Customizations["hat"] = new PersonalLoadoutCustomization { Color = "#FF00FF" };
        current.SetLoadout(role);
        var snapshot = CharacterDraftHistory.CopyProfile(current);
        Assert.That(HumanoidProfileEditor.SamePreviewEquipment(snapshot, current.WithName("Мира")), Is.True);
        Assert.That(HumanoidProfileEditor.SamePreviewEquipment(snapshot.WithBankBalance(150), current.WithBankBalance(0)), Is.False);
        Assert.That(HumanoidProfileEditor.SamePreviewEquipment(snapshot, current.WithAge(19)), Is.False);
        Assert.That(HumanoidProfileEditor.SamePreviewEquipment(snapshot, current.WithCompany("Other")), Is.False);
        role.Customizations["hat"].Color = "#FFFFFF";
        Assert.That(HumanoidProfileEditor.SamePreviewEquipment(snapshot, current), Is.False);
    }

    [Test]
    public void MarkingToolSurvivesUndoWithoutCreatingAnEdit()
    {
        var history = new CharacterDraftHistory();
        var profile = new HumanoidCharacterProfile().WithName("Мира");
        history.Start(profile, new());
        history.SyncCombined(new() { "Wings" });
        Assert.That(history.CanMove(false, true), Is.False);
        history.Record(profile.WithName("Ирина"), new() { "Wings" });
        var original = history.Move(false, true)!;
        Assert.That(original.Combined, Does.Contain("Wings"));
        Assert.That(history.CanMove(false, true), Is.False);
    }

    [Test]
    public void GestureIsOneEditAndBranchClearsRedo()
    {
        var history = new CharacterDraftHistory();
        var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human");
        history.Start(profile, new());
        for (var i = 1; i <= 50; i++)
            history.Record(profile.WithFlavorText(new string('я', i)), new(), "flavor");
        history.EndGroup();
        history.Record(profile.WithFlavorText("Текст"), new(), "flavor");
        Assert.That(history.Move(false, true)!.Profile.FlavorText.Length, Is.EqualTo(50));
        Assert.That(history.Move(false, true)!.Profile.FlavorText, Is.EqualTo(profile.FlavorText));
        Assert.That(history.CanMove(false, true), Is.False);
        history.Record(profile.WithName("Другое имя"), new());
        Assert.That(history.CanMove(true, true), Is.False);
    }

    [Test]
    public void HistoryLimitDoesNotMoveTheComparisonBaseline()
    {
        var history = new CharacterDraftHistory();
        var profile = new HumanoidCharacterProfile().WithName("Мира");
        history.Start(profile, new());
        for (var i = 1; i <= 60; i++) history.Record(profile.WithName($"Имя {i}"), new());
        for (var i = 59; i >= 28; i--)
            Assert.That(history.Move(false, true)!.Profile.Name, Is.EqualTo($"Имя {i}"));
        Assert.That(history.Move(false, true), Is.Null);
        Assert.That(history.Original!.Name, Is.EqualTo("Мира"));
    }

    [Test]
    public void LocalTattooAppendsOnceAndRejectsLateRetriesOrAnotherDraft()
    {
        const string payload = """{"id":"local","part":"Chest","direction":0,"draftId":7,"expectedCount":1}""";
        Assert.That(TguiActionData.TryParse(payload, out var args), Is.True);
        var existing = new Tattoo();
        Assert.That(HumanoidProfileEditor.MatchesTattooSlot(args!, 7, 1), Is.True);
        Assert.That(TattooEditorData.TryApply("tattoo-add", args!, [existing], out var next, out var error), Is.True, error);
        Assert.That(next, Has.Count.EqualTo(2));
        Assert.That(next[0].Id, Is.EqualTo(existing.Id));
        Assert.That(next[^1].Id, Is.Not.EqualTo(existing.Id).And.Not.EqualTo("local"));
        Assert.That(HumanoidProfileEditor.MatchesTattooSlot(args!, 7, next.Count), Is.False);
        Assert.That(HumanoidProfileEditor.MatchesTattooSlot(args!, 8, 1), Is.False);
    }

    [Test]
    public void TattooAccessIsRecheckedBeforeUndoAndRedo()
    {
        var history = new CharacterDraftHistory();
        var profile = new HumanoidCharacterProfile();
        history.Start(profile, new());
        profile.Appearance.Tattoos.Add(new Tattoo());
        Assert.That(history.Record(profile, new()), Is.True);
        Assert.That(history.Move(false, false), Is.Null);
        Assert.That(history.Move(false, true)!.Profile.Appearance.Tattoos, Is.Empty);
        Assert.That(history.Move(true, false), Is.Null);
        Assert.That(history.Move(true, true)!.Profile.Appearance.Tattoos, Has.Count.EqualTo(1));
    }
}
