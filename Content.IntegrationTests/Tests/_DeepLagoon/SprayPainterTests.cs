using System.Linq;
using System.Numerics;
using Content.Client._Exodus.Decals;
using DecalPlacementSystem = Content.Client.Decals.DecalPlacementSystem;
using Content.Client.Decals.UI;
using Content.Client.SprayPainter.UI;
using Content.IntegrationTests.Tests.Interaction;
using Content.Server.Atmos.Piping.Components;
using Content.Server.Decals;
using Content.Server.Storage.Components;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server.Storage.EntitySystems;
using Content.Client.Storage.Visualizers;
using Content.Shared.Lock;
using Content.Shared.Access.Components;
using Content.Client.Lock.Visualizers;
using Content.Shared.Storage;
using Content.Shared.Decals;
using Content.Shared.Doors.Components;
using Content.Shared.Input;
using Content.Shared.Interaction;
using Content.Shared.SprayPainter;
using Content.Shared.SprayPainter.Components;
using Content.Shared.Verbs;
using Robust.Shared.Audio.Components;
using Robust.Client.GameObjects;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Input;
using Robust.Shared.Localization;
using Robust.Shared.Prototypes;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

#nullable enable annotations

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class SprayPainterTests : InteractionTest
{
    private EntityUid Painter => HandSys.GetActiveItem(SPlayer)!.Value;

    private void Message(BoundUserInterfaceMessage message, EntityUid? painter = null)
    {
        message.Actor = SPlayer;
        message.UiKey = SprayPainterUiKey.Key;
        SEntMan.EventBus.RaiseLocalEvent(painter ?? Painter, (object) message);
    }

    private async Task SetMode(SprayPainterMode mode)
    {
        await Server.WaitPost(() => Message(new SprayPainterModeMessage(mode)));
        await RunTicks(10);
    }

    [Test]
    public async Task CustomColorKeepsLatestSliderEdit()
    {
        await PlaceInHands("SprayPainter");
        await SpawnTarget("CrateGenericSteel");
        await SetMode(SprayPainterMode.Crates);
        var window = await OpenPainter();
        var last = Color.White;
        await Client.WaitAssertion(() =>
        {
            var picker = window.FindControl<ColorSelectorSliders>("CustomColor");
            var rows = picker.GetChild(0).GetChild(1);
            var sliders = rows.Children.SelectMany(row => row.Children.OfType<Slider>()).ToArray();
            var numbers = rows.Children.SelectMany(row => row.Children.OfType<SpinBox>()).ToArray();
            var entries = CEntMan.System<Content.Client.SprayPainter.SprayPainterSystem>().CrateEntries;
            var state = new SprayPainterComponent { Mode = SprayPainterMode.Crates };
            var send = window.OnCustomColorPicked!;
            var sent = 0;
            window.OnCustomColorPicked = color =>
            {
                sent++;
                send(color);
            };

            sliders[1].Value = 0.25f;
            state.CrateColor = picker.Color;
            sliders[1].Value = 0.75f;
            sliders[2].Value = 0.5f;
            sliders[3].Value = 0.25f;
            last = picker.Color;
            window.Populate(entries, state);
            TestContext.Out.WriteLine($"Local {last.ToHex()}, echo {state.CrateColor.ToHex()}, displayed {picker.Color.ToHex()}");
            Assert.That(picker.Color, Is.EqualTo(last));
            Assert.That(sliders[1].Value, Is.EqualTo(0.75f));
            Assert.That(numbers[1].Value, Is.EqualTo(191));
            Assert.That(numbers[3].Value, Is.EqualTo(25));
            Assert.That(sent, Is.EqualTo(4));
            window.OnModePicked!.Invoke(SprayPainterMode.Pipes);
        });
        await RunTicks(10);
        await Server.WaitAssertion(() =>
        {
            var painter = SEntMan.GetComponent<SprayPainterComponent>(Painter);
            Assert.That(painter.Mode, Is.EqualTo(SprayPainterMode.Pipes));
            Assert.That(painter.CrateColor, Is.EqualTo(last));
        });
        await ClickControl(window.FindControl<Button>("CratesTab"));
        await RunTicks(10);
        Assert.That(window.FindControl<ColorSelectorSliders>("CustomColor").Color, Is.EqualTo(last));
        await Interact();
        await RunTicks(10);
        await Client.WaitAssertion(() => Assert.That(CEntMan.GetComponent<SpriteComponent>(CTarget!.Value)
            [StorageVisualLayers.Base].Color, Is.EqualTo(last.WithAlpha(1f))));
        await Server.WaitPost(() => Message(new SprayPainterCustomColorMessage(Color.Gold)));
        await RunTicks(10);
        Assert.That(window.FindControl<ColorSelectorSliders>("CustomColor").Color, Is.EqualTo(Color.Gold));
    }

    [Test]
    public async Task ColorDragCommitsOnceBeforeUseSwitchAndClose()
    {
        await PlaceInHands("SprayPainter");
        await SpawnTarget("CrateGenericSteel");
        await SetMode(SprayPainterMode.Crates);
        var window = await OpenPainter();
        var colors = 0;
        var decals = 0;
        var sendColor = window.OnCustomColorPicked!;
        var sendSettings = window.OnDecalSettings!;
        await Client.WaitPost(() =>
        {
            window.OnCustomColorPicked = color => { colors++; sendColor(color); };
            window.OnDecalSettings = (decal, snap) => { decals++; sendSettings(decal, snap); };
        });

        async Task<Color> Drag(string name, int channel, System.Func<Task>? finishHeld = null)
        {
            var picker = window.FindControl<ColorSelectorSliders>(name);
            var row = picker.GetChild(0).GetChild(1).GetChild(channel);
            var slider = row.Children.OfType<Slider>().Single();
            var start = slider.Size / 2;
            var outside = slider.Size + new Vector2(32);
            var before = colors + decals;
            await Client.DoGuiEvent(slider, new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick,
                BoundKeyState.Down, default, true, start, start * slider.UIScale));
            await Client.WaitAssertion(() =>
            {
                for (var i = 1; i <= 8; i++)
                {
                    slider.Value = i / 16f + 0.125f;
                    Assert.That(channel == 1 ? picker.Color.G : picker.Color.A, Is.EqualTo(slider.Value));
                }
                Assert.That(row.Children.OfType<SpinBox>().Single().Value, Is.EqualTo(channel == 1 ? 159 : 62));

                // A preset update may arrive after the next drag started, before its first send.
                var local = picker.Color;
                var state = new SprayPainterComponent
                {
                    Mode = name == "CustomColor" ? SprayPainterMode.Crates : SprayPainterMode.Decals,
                    CrateColor = channel == 1 ? Color.Blue : Color.Red,
                    DecalColor = channel == 1 ? Color.Blue : Color.Red,
                    DecalId = "heart",
                };
                window.Populate(CEntMan.System<Content.Client.SprayPainter.SprayPainterSystem>().CrateEntries, state);
                Assert.That(picker.Color, Is.EqualTo(local));
            });
            var final = picker.Color;
            Assert.That(colors + decals, Is.EqualTo(before), $"{name} sent while dragging");
            if (finishHeld != null)
            {
                await finishHeld();
                Assert.That(colors + decals, Is.EqualTo(before + 1), $"{name} must commit before release");
            }

            if (window.IsOpen)
                await Client.DoGuiEvent(slider, new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick,
                    BoundKeyState.Up, default, true, outside, outside * slider.UIScale));
            Assert.That(colors + decals, Is.EqualTo(before + 1), $"{name} must commit exactly once");
            return final;
        }

        var paint = await Drag("CustomColor", 1);
        await PressKey(EngineKeyFunctions.Use);
        await RunTicks(10);
        await AwaitDoAfters();
        await RunTicks(10);
        await Client.WaitAssertion(() => Assert.That(CEntMan.GetComponent<SpriteComponent>(CTarget!.Value)
            [StorageVisualLayers.Base].Color, Is.EqualTo(paint)));
        var translucent = await Drag("CustomColor", 3, () => ClickControl(window.FindControl<Button>("DecalsTab")));
        await RunTicks(10);
        await Server.WaitAssertion(() =>
        {
            var painter = SEntMan.GetComponent<SprayPainterComponent>(Painter);
            Assert.That(painter.Mode, Is.EqualTo(SprayPainterMode.Decals));
            Assert.That(painter.CrateColor, Is.EqualTo(translucent));
        });
        var selected = await Drag("DecalColor", 3);
        await RunTicks(10);
        await Server.WaitAssertion(() => Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).DecalColor,
            Is.EqualTo(selected)));
        var closed = await Drag("DecalColor", 1, () => Client.WaitPost(window.Close));
        await RunTicks(10);
        await Server.WaitAssertion(() => Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).DecalColor,
            Is.EqualTo(closed)));
        Assert.That(colors, Is.EqualTo(2));
        Assert.That(decals, Is.EqualTo(2));
    }

    [Test]
    public async Task TabsSwitchBeforeTheNextTick()
    {
        await PlaceInHands("SprayPainter");
        var window = await OpenPainter();
        await ToggleEraser();
        await RunTicks(10);
        var picker = window.FindControl<ColorSelectorSliders>("CustomColor");
        var decalPicker = window.FindControl<ColorSelectorSliders>("DecalColor");
        var grid = window.FindControl<GridContainer>("Grid");
        var tab = window.FindControl<Button>("CratesTab");
        Assert.That(window.FindControl<Button>("Eyedropper").Disabled);
        var startTick = CTiming.CurTick;
        var center = new ScreenCoordinates(tab.GlobalPixelPosition + tab.PixelSize / 2, tab.Window?.Id ?? default);
        foreach (var state in new[] { BoundKeyState.Down, BoundKeyState.Up })
            await Client.DoGuiEvent(tab, new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick,
                state, center, true, tab.Size / 2, tab.PixelSize / 2));

        await Client.WaitAssertion(() =>
        {
            void Edit(ColorSelectorSliders control, Color color)
            {
                control.Color = color;
                control.OnColorChanged!.Invoke(color);
            }

            Assert.That(tab.Pressed && window.FindControl<Label>("CrateHint").Visible);
            Assert.That(window.FindControl<Button>("Eyedropper").Disabled, Is.False);
            Edit(picker, Color.Purple);
            window.OnModePicked!(SprayPainterMode.Lockers);
            Assert.That(window.FindControl<CheckBox>("WallStyles").Visible);
            Edit(picker, Color.Gold);
            window.OnModePicked(SprayPainterMode.Decals);
            Assert.That(window.FindControl<BoxContainer>("DecalPanel").Visible);
            var first = grid.GetChild(0);
            Edit(decalPicker, Color.Cyan);
            window.OnModePicked(SprayPainterMode.Pipes);
            Assert.That(window.FindControl<ItemList>("ColorList").Visible);
            Edit(picker, Color.Red);
            window.OnModePicked(SprayPainterMode.Decals);
            Assert.That(grid.GetChild(0), Is.SameAs(first));
            Assert.That(decalPicker.Color, Is.EqualTo(Color.Cyan));
            window.OnModePicked(SprayPainterMode.Crates);
            Assert.That(picker.Color, Is.EqualTo(Color.Purple));
            window.FindControl<Button>("PipesTab").Pressed = true;
            window.OnModePicked((SprayPainterMode) byte.MaxValue);
            Assert.That(tab.Pressed && window.FindControl<Label>("CrateHint").Visible);
            Assert.That(CTiming.CurTick, Is.EqualTo(startTick));
        });

        for (var i = 0; i < 10; i++)
        {
            await RunTicks(1);
            Assert.That(tab.Pressed && window.FindControl<Label>("CrateHint").Visible);
        }
        await Server.WaitAssertion(() =>
        {
            var painter = SEntMan.GetComponent<SprayPainterComponent>(Painter);
            Assert.That(painter.Mode, Is.EqualTo(SprayPainterMode.Crates));
            Assert.That(painter.Erasing, Is.False);
            Assert.That(painter.CrateColor, Is.EqualTo(Color.Purple));
            Assert.That(painter.LockerColor, Is.EqualTo(Color.Gold));
            Assert.That(painter.DecalColor, Is.EqualTo(Color.Cyan));
            Assert.That(painter.PipeColor, Is.EqualTo(Color.Red));
        });
        await SetMode(SprayPainterMode.Lockers);
        Assert.That(window.FindControl<Button>("LockersTab").Pressed);
        Assert.That(picker.Color, Is.EqualTo(Color.Gold));
    }

    [Test]
    public async Task PlaceDecalOneTickAfterTabClick()
    {
        await PlaceInHands("SprayPainter");
        await SetMode(SprayPainterMode.Decals);
        await Server.WaitPost(() => Message(new SprayPainterDecalSettingsMessage(
            new Decal(Vector2.Zero, "heart", Color.Purple, Angle.Zero, 0, true), false)));
        await SetMode(SprayPainterMode.Pipes);
        var window = await OpenPainter();
        Assert.That(window.FindControl<Button>("PipesTab").Pressed);
        var grid = SEntMan.GetComponent<DecalGridComponent>(MapData.Grid);
        var initial = grid.DecalIndex.Keys.ToHashSet();

        // ClickControl advances the simulation between button events.
        var tab = window.FindControl<Button>("DecalsTab");
        var center = new ScreenCoordinates(tab.GlobalPixelPosition + tab.PixelSize / 2, tab.Window?.Id ?? default);
        var tick = CTiming.CurTick;
        foreach (var state in new[] { BoundKeyState.Down, BoundKeyState.Up })
            await Client.DoGuiEvent(tab, new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick,
                state, center, true, tab.Size / 2, tab.PixelSize / 2));

        await RunTicks(1);
        Assert.That(CTiming.CurTick, Is.EqualTo(tick + 1));
        await PressKey(EngineKeyFunctions.Use);
        await RunTicks(10);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).Mode, Is.EqualTo(SprayPainterMode.Decals));
            Assert.That(grid.DecalIndex.Count, Is.EqualTo(initial.Count + 1));
            var target = Transform.WithEntityId(SEntMan.GetCoordinates(TargetCoords), MapData.Grid).Position;
            var decal = SEntMan.System<DecalSystem>().GetDecalsInRange(MapData.Grid, target)
                .Single(entry => !initial.Contains(entry.Index)).Decal;
            Assert.That(decal.Id, Is.EqualTo("heart"));
            Assert.That(decal.Color, Is.EqualTo(Color.Purple));
            Assert.That(decal.Coordinates, Is.EqualTo(target - new Vector2(.5f)));
        });
    }

    [Test]
    public async Task ModesKeepSeparateColorsAndPresets()
    {
        await PlaceInHands("SprayPainter");
        EntityUid other = default;
        await Server.WaitAssertion(() =>
        {
            other = SEntMan.SpawnEntity("SprayPainter", MapData.GridCoords);
            Message(new SprayPainterCustomColorMessage(Color.Purple));
        });
        await SetMode(SprayPainterMode.Pipes);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).Mode, Is.EqualTo(SprayPainterMode.Pipes));
            Message(new SprayPainterColorPickedMessage("distro"));
            var component = SEntMan.GetComponent<SprayPainterComponent>(Painter);
            Assert.That(component.PipeColor, Is.EqualTo(component.ColorPalette["distro"]));
            Message(new SprayPainterCustomColorMessage(Color.Cyan));
            Assert.That(component.PickedColor, Is.Null);
        });
        await SetMode(SprayPainterMode.Decals);
        await Server.WaitPost(() => Message(new SprayPainterCustomColorMessage(Color.Green)));
        await SetMode(SprayPainterMode.Crates);
        await Server.WaitPost(() =>
        {
            Message(new SprayPainterCustomColorMessage(Color.Gold));
            Message(new SprayPainterModeMessage(SprayPainterMode.Pipes), other);
            Message(new SprayPainterModeMessage((SprayPainterMode) 255));
            Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).Mode, Is.EqualTo(SprayPainterMode.Crates));
        });
        await SetMode(SprayPainterMode.Airlocks);
        await Server.WaitAssertion(() =>
        {
            var component = SEntMan.GetComponent<SprayPainterComponent>(Painter);
            Assert.That(component.Mode, Is.EqualTo(SprayPainterMode.Airlocks));
            Assert.That(component.CrateColor, Is.EqualTo(Color.Gold));
            Assert.That(component.AirlockColor, Is.EqualTo(Color.Purple));
            Assert.That(component.PipeColor, Is.EqualTo(Color.Cyan));
            Assert.That(component.DecalColor, Is.EqualTo(Color.Green));
            Assert.That(SEntMan.GetComponent<SprayPainterComponent>(other).Mode, Is.EqualTo(SprayPainterMode.Airlocks));
            Assert.That(SEntMan.GetComponent<SprayPainterComponent>(other).AirlockColor, Is.EqualTo(Color.White));
        });
    }

    [Test]
    public async Task ExistingAirlockStylesAndPipesAcceptCustomColors()
    {
        await PlaceInHands("SprayPainter");
        await SpawnTarget("Airlock");
        await RunTicks(10);
        await Client.WaitAssertion(() => Assert.That(CEntMan.GetComponent<PaintableAirlockComponent>(CTarget!.Value).PaintColor,
            Is.EqualTo(Color.White)));
        await Server.WaitPost(() => Message(new SprayPainterCustomColorMessage(Color.Purple)));
        await Interact();
        await Server.WaitAssertion(() => Assert.That(SEntMan.GetComponent<PaintableAirlockComponent>(STarget!.Value).PaintColor,
            Is.EqualTo(Color.Purple)));
        await RunTicks(10);
        await Client.WaitAssertion(() =>
        {
            var target = CTarget!.Value;
            Assert.That(CEntMan.GetComponent<PaintableAirlockComponent>(target).PaintColor, Is.EqualTo(Color.Purple),
                "The changed paint state must arrive on the actual connected client");
            var sprite = CEntMan.GetComponent<SpriteComponent>(target);
            Assert.That(CEntMan.System<SpriteSystem>().LayerMapTryGet((target, sprite), DoorVisualLayers.Base, out var layer, false), Is.True);
            Assert.That(sprite[layer].Color, Is.EqualTo(Color.Purple),
                "The generated state callback must update the existing airlock sprite after replication");
        });
        await Delete(STarget!.Value);
        await SpawnTarget("GasPipeStraight");
        await SetMode(SprayPainterMode.Pipes);
        await Server.WaitPost(() => Message(new SprayPainterCustomColorMessage(Color.Cyan)));
        await Interact();
        await Server.WaitAssertion(() => Assert.That(SEntMan.GetComponent<AtmosPipeColorComponent>(STarget!.Value).Color,
            Is.EqualTo(Color.Cyan)));
    }

    [Test]
    public async Task DockingAirlocksTintWithoutReplacingTheirStyle()
    {
        await PlaceInHands("SprayPainter");
        await Server.WaitPost(() =>
        {
            var styles = SEntMan.System<Content.Server.SprayPainter.SprayPainterSystem>().Styles;
            var chemistry = styles.FindIndex(x => x.Name == "chemistry");
            Assert.That(chemistry, Is.GreaterThanOrEqualTo(0));
            Message(new SprayPainterSpritePickedMessage(chemistry));
            Message(new SprayPainterCustomColorMessage(Color.Cyan.WithAlpha(0f)));
        });
        foreach (var id in new[] { "AirlockShuttle", "AirlockGlassShuttle" })
        {
            await SpawnTarget(id);
            await RunTicks(10);
            var sprite = CEntMan.GetComponent<SpriteComponent>(CTarget!.Value);
            var original = sprite.BaseRSI;
            var lights = sprite[DoorVisualLayers.BaseUnlit].Rsi;
            var bolts = sprite[DoorVisualLayers.BaseBolted].Rsi;
            await Interact();
            await RunTicks(10);
            await Server.WaitAssertion(() =>
            {
                var target = STarget!.Value;
                var airlock = SEntMan.GetComponent<PaintableAirlockComponent>(target);
                Assert.That(airlock.Department, Is.Null);
                Assert.That(airlock.PaintColor, Is.EqualTo(Color.Cyan));
                Assert.That(SEntMan.System<SharedAppearanceSystem>().TryGetData<string>(target, DoorVisuals.BaseRSI, out _), Is.False);
                Assert.That(SEntMan.GetComponent<Content.Server.Shuttles.Components.DockingComponent>(target).Docked, Is.False);
                SEntMan.System<Content.Shared.Doors.Systems.SharedDoorSystem>().StartOpening(target);
            });
            await RunTicks(10);
            await Client.WaitAssertion(() =>
            {
                Assert.That(CEntMan.GetComponent<DoorComponent>(CTarget!.Value).State, Is.Not.EqualTo(DoorState.Closed));
                Assert.That(sprite.BaseRSI, Is.SameAs(original));
                Assert.That(sprite[DoorVisualLayers.Base].Color, Is.EqualTo(Color.Cyan));
                Assert.That(sprite[DoorVisualLayers.BaseUnlit].Rsi, Is.SameAs(lights));
                Assert.That(sprite[DoorVisualLayers.BaseBolted].Rsi, Is.SameAs(bolts));
                Assert.That(sprite[DoorVisualLayers.BaseBolted].Color, Is.EqualTo(Color.White));
            });
            await Delete(STarget!.Value);
        }
    }

    [Test]
    public async Task SamplePaintAcrossTabsWithoutRepaintingTheSource()
    {
        await PlaceInHands("SprayPainter");
        await SpawnTarget("CrateGenericSteel");
        var window = await OpenPainter();
        var pick = window.FindControl<Button>("Eyedropper");
        var tool = Client.ResolveDependency<IDecalPlacementManager>();
        var custom = window.FindControl<ColorSelectorSliders>("CustomColor");

        async Task Tab(string name)
        {
            await ClickControl(window.FindControl<Button>(name + "Tab"));
            await RunTicks(5);
            Assert.That(pick.Visible && !pick.Disabled);
        }

        async Task Choose(Color color)
        {
            await Client.WaitPost(() =>
            {
                custom.Color = color;
                custom.OnColorChanged!.Invoke(color);
            });
            await RunTicks(5);
        }

        async Task Sample(Color expected)
        {
            await ClickControl(pick);
            Assert.That(tool.EyedropperActive);
            await PressKey(EngineKeyFunctions.Use);
            await RunTicks(5);
            Assert.That(tool.EyedropperActive, Is.False);
            await Server.WaitAssertion(() =>
                Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).SelectedColor, Is.EqualTo(expected)));
        }

        await Tab("Crates");
        var list = window.FindControl<ItemList>("SpriteList");
        await Client.WaitPost(() => list[(int) CratePaintStyle.Military].Selected = true);
        await Choose(Color.Purple);
        await Sample(Color.Purple); // No tint on the crate yet.
        await Interact();
        await Client.WaitPost(() => list[(int) CratePaintStyle.Medical].Selected = true);
        await Choose(Color.Red);
        await Sample(Color.Purple);
        Assert.That(custom.Color, Is.EqualTo(Color.Purple));
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).CrateStyle, Is.EqualTo(CratePaintStyle.Medical));
            Assert.That(SEntMan.System<SharedAppearanceSystem>().TryGetData<CratePaintStyle>(STarget!.Value,
                StorageVisuals.CrateStyle, out var style) && style == CratePaintStyle.Military);
        });

        await Tab("Lockers");
        await Sample(Color.Purple);
        await Delete(STarget!.Value);
        await SpawnTarget("LockerSteel");
        await Choose(Color.Gold);
        await Interact();
        await Tab("Pipes");
        await Sample(Color.Gold);
        await Delete(STarget!.Value);
        await SpawnTarget("GasPipeStraight");
        await Choose(Color.Cyan);
        await Interact();
        await Tab("Airlocks");
        await Sample(Color.Cyan);
        await Delete(STarget!.Value);
        await SpawnTarget("Airlock");
        await Choose(Color.Red);
        await Interact();
        await Tab("Decals");
        await Sample(Color.Red);
        await Tab("Pipes");
        await ClickControl(pick);
        await PressKey(EngineKeyFunctions.UseSecondary);
        Assert.That(tool.EyedropperActive, Is.False);
        await ClickControl(pick);
        await Tab("Crates");
        Assert.That(tool.EyedropperActive, Is.False);
        Assert.That(CEntMan.System<DecalPlacementSystem>().GetActiveDecal().Decal, Is.Null);
    }

    [Test]
    public async Task StoragePaintSurvivesRepeatedParking()
    {
        await PlaceInHands("SprayPainter");
        await SetMode(SprayPainterMode.Crates);
        var parking = SEntMan.System<ParkingSystem>();
        var berth = new EntityCoordinates(MapData.MapUid, new Vector2(4, 0));
        var grid = EntityUid.Invalid;
        var blue = Color.FromHex("#3377CC");
        var green = Color.FromHex("#28B379");
        var cases = new (string Id, Color? Tint, CratePaintStyle Style, string Sheet)[]
        {
            ("CrateGenericSteel", null, CratePaintStyle.Original, "generic"),
            ("CrateGenericSteel", blue, CratePaintStyle.Medical, "medical"),
            ("CrateGenericSteel", green, CratePaintStyle.Engineering, "engineering"),
            ("CrateGenericSteel", Color.White, CratePaintStyle.Original, "generic"),
            ("LockerSteel", green, CratePaintStyle.Original, "closet"),
        };
        var targets = new EntityUid[cases.Length];
        var identities = new Guid[cases.Length];
        var locked = false;
        await Server.WaitAssertion(() =>
        {
            var ship = MapSystem.CreateGridEntity(MapId);
            grid = ship.Owner;
            Transform.SetCoordinates(grid, berth);
            var floor = new Tile(TileMan["Plating"].TileId);
            for (var i = 0; i < cases.Length; i++)
            {
                MapSystem.SetTile(ship, new Vector2i(i, 0), floor);
                MapSystem.SetTile(ship, new Vector2i(i, 1), floor);
                var at = new EntityCoordinates(grid, i + .5f, .5f);
                targets[i] = SEntMan.SpawnAttachedTo(cases[i].Id, at);
                var item = SEntMan.SpawnAttachedTo("Crowbar", at);
                Assert.That(SEntMan.System<EntityStorageSystem>().Insert(item, targets[i]));
            }

            parking.RegisterPurchasedShip(grid, Guid.NewGuid(), 1000, "", "Captain");
            for (var i = 0; i < targets.Length; i++)
                identities[i] = SEntMan.GetComponent<ParkingOriginalComponent>(targets[i]).Identity;
        });

        for (var i = 1; i < cases.Length; i++)
        {
            var (id, tint, style, _) = cases[i];
            var target = targets[i];
            await Server.WaitPost(() => Transform.SetCoordinates(SPlayer, new EntityCoordinates(grid, i + .5f, 1.5f)));
            await RunTicks(5);

            async Task Paint(Color color, int index)
            {
                await Server.WaitPost(() =>
                {
                    Message(new SprayPainterCustomColorMessage(color));
                    Message(new SprayPainterSpritePickedMessage(index));
                });
                await Interact(target, new EntityCoordinates(grid, i + .5f, .5f));
                await RunTicks(5);
            }

            if (id == "LockerSteel")
            {
                await SetMode(SprayPainterMode.Lockers);
                await Paint(green, (int) LockerPaintStyle.Tactical);
                locked = SEntMan.GetComponent<LockComponent>(target).Locked;
            }
            else if (tint is { } color)
            {
                if (style != CratePaintStyle.Medical)
                    await Paint(blue, (int) CratePaintStyle.Medical);
                await Paint(color, (int) style);
            }
        }
        await Server.WaitPost(() => Transform.SetCoordinates(SPlayer, SEntMan.GetCoordinates(PlayerCoords)));

        for (var cycle = 0; cycle <= 2; cycle++)
        {
            if (cycle > 0)
            {
                var snapshot = "";
                await Server.WaitPost(() =>
                {
                    snapshot = parking.FilteredSnapshot(grid, preserveUpgrades: true);
                    SEntMan.DeleteEntity(grid);
                });
                await RunTicks(5);
                await Server.WaitPost(() =>
                {
                    grid = parking.LoadSnapshot(snapshot);
                    Transform.SetCoordinates(grid, berth);
                    var originals = SEntMan.GetComponent<ParkingShuttleComponent>(grid).OriginalItems;
                    for (var i = 0; i < targets.Length; i++)
                        targets[i] = originals[identities[i]];
                });
            }

            await RunTicks(10);
            await Server.WaitAssertion(() =>
            {
                var appearance = SEntMan.System<SharedAppearanceSystem>();
                for (var i = 0; i < targets.Length; i++)
                {
                    var target = targets[i];
                    var (id, tint, style, _) = cases[i];
                    var storage = SEntMan.GetComponent<EntityStorageComponent>(target);
                    Assert.That(storage.Open, Is.False);
                    Assert.That(SEntMan.GetComponent<MetaDataComponent>(storage.Contents.ContainedEntities.Single()).EntityPrototype!.ID,
                        Is.EqualTo("Crowbar"));
                    var painted = appearance.TryGetData<Color>(target, StorageVisuals.CratePaint, out var actual);
                    Assert.That(painted, Is.EqualTo(tint != null), $"Cycle {cycle}, {id}, {style}");
                    if (tint == null)
                        continue;
                    Assert.That(actual, Is.EqualTo(tint.Value));
                    if (id == "LockerSteel")
                    {
                        Assert.That(SEntMan.GetComponent<LockComponent>(target).Locked, Is.EqualTo(locked));
                        Assert.That(appearance.TryGetData<LockerPaintStyle>(target, StorageVisuals.LockerStyle, out var locker));
                        Assert.That(locker, Is.EqualTo(LockerPaintStyle.Tactical));
                    }
                    else
                    {
                        Assert.That(appearance.TryGetData<CratePaintStyle>(target, StorageVisuals.CrateStyle, out var crate));
                        Assert.That(crate, Is.EqualTo(style));
                    }
                }
            });
            await Client.WaitAssertion(() =>
            {
                for (var i = 0; i < targets.Length; i++)
                {
                    var sprite = CEntMan.GetComponent<SpriteComponent>(ToClient(targets[i]));
                    foreach (var key in new[] { StorageVisualLayers.Base, StorageVisualLayers.Door })
                    {
                        Assert.That(sprite[key].Color, Is.EqualTo(cases[i].Tint ?? Color.White));
                        Assert.That(sprite[key].ActualRsi?.Path.ToString(), Does.EndWith($"/{cases[i].Sheet}.rsi"));
                    }
                }
            });
        }
    }

    [Test]
    public async Task RepaintSameSteelCrateFromOpenWindow()
    {
        await PlaceInHands("SprayPainter");
        await SpawnTarget("CrateGenericSteel");
        var target = STarget!.Value;
        EntityUid item = default;
        await Server.WaitPost(() =>
        {
            item = SEntMan.SpawnAtPosition("Crowbar", SEntMan.GetCoordinates(TargetCoords));
            Assert.That(SEntMan.System<EntityStorageSystem>().Insert(item, target));
        });
        var window = await OpenPainter();
        await ClickControl(window.FindControl<Button>("CratesTab"));
        await RunTicks(10);
        var list = window.FindControl<ItemList>("SpriteList");
        foreach (var (style, file) in new[]
                 {
                     (CratePaintStyle.Medical, "medical"),
                     (CratePaintStyle.Engineering, "engineering"),
                     (CratePaintStyle.Military, "milequipment"),
                     (CratePaintStyle.Medical, "medical"),
                     (CratePaintStyle.Original, "generic"),
                 })
        {
            await Client.WaitPost(() => list[(int) style].Selected = true);
            await RunTicks(10);
            await Server.WaitAssertion(() => Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).CrateStyle, Is.EqualTo(style)));
            if (style == CratePaintStyle.Engineering)
            {
                await Interact(awaitDoAfters: false);
                await RunTicks(12);
                Assert.That(ActiveDoAfters.Count(), Is.EqualTo(1));
            }
            await Interact();
            await RunTicks(10);
            Assert.That(STarget, Is.EqualTo(target));
            await Server.WaitAssertion(() =>
            {
                Assert.That(SEntMan.GetComponent<MetaDataComponent>(target).EntityPrototype!.ID, Is.EqualTo("CrateGenericSteel"));
                Assert.That(SEntMan.GetComponent<EntityStorageComponent>(target).Contents.ContainedEntities.Single(), Is.EqualTo(item));
            });
            await Client.WaitAssertion(() =>
            {
                var sprite = CEntMan.GetComponent<SpriteComponent>(CTarget!.Value);
                foreach (var key in new[] { StorageVisualLayers.Base, StorageVisualLayers.Door })
                {
                    Assert.That(sprite[key].Visible, Is.True);
                    Assert.That(sprite[key].ActualRsi?.Path.ToString(), Does.EndWith($"/{file}.rsi"));
                    Assert.That(sprite[key].RsiState.Name, Is.EqualTo(key == StorageVisualLayers.Base ? "base" : "closed"));
                }
            });
        }
        foreach (var tint in new[] { Color.Cyan, Color.Gold, Color.White })
        {
            await Client.WaitPost(() => window.OnCustomColorPicked!.Invoke(tint));
            await RunTicks(10);
            await Interact();
            await RunTicks(10);
            await Client.WaitAssertion(() =>
            {
                var sprite = CEntMan.GetComponent<SpriteComponent>(CTarget!.Value);
                Assert.That(sprite[StorageVisualLayers.Base].Color, Is.EqualTo(tint));
                Assert.That(sprite[StorageVisualLayers.Door].Color, Is.EqualTo(tint));
            });
        }
    }

    [Test]
    public async Task LockerStylesKeepContentsLockAndDoorStates()
    {
        await PlaceInHands("SprayPainter");
        var window = await OpenPainter();
        await ClickControl(window.FindControl<Button>("LockersTab"));
        await RunTicks(10);
        var list = window.FindControl<ItemList>("SpriteList");
        Assert.That(list.All(row => (int) row.Metadata! == 0 || ((LockerPaintStyle) (int) row.Metadata!).Group() == StoragePaintGroup.Regular));
        Assert.That(window.FindControl<ItemList>("ColorList").Visible, Is.False);
        foreach (var id in new[] { "ClosetSteelBase", "LockerSteel" })
        {
            await SpawnTarget(id);
            var target = STarget!.Value;
            var secure = id == "LockerSteel";
            var original = secure ? "secure" : "generic";
            if (secure)
            {
                await ClickControl(window.FindControl<CheckBox>("SecureStyles"));
                await RunTicks(10);
            }
            var locked = false;
            EntityUid item = default;
            await Server.WaitPost(() =>
            {
                item = SEntMan.SpawnAtPosition("Crowbar", SEntMan.GetCoordinates(TargetCoords));
                Assert.That(SEntMan.System<EntityStorageSystem>().Insert(item, target));
                if (!secure)
                    return;
                locked = SEntMan.GetComponent<LockComponent>(target).Locked;
                SEntMan.GetComponent<AccessReaderComponent>(target).AccessLists.Add(new() { "Captain" });
            });
            await ToggleEraser();
            await RunTicks(10);
            foreach (var (style, body) in new[]
                     {
                         (secure ? LockerPaintStyle.Tactical : LockerPaintStyle.Emergency, secure ? "tac" : "emergency"),
                         (secure ? LockerPaintStyle.Medical : LockerPaintStyle.Fire, secure ? "med_secure" : "fire"),
                         (LockerPaintStyle.Original, original),
                     })
            {
                await Client.WaitPost(() => list.Single(row => (int) row.Metadata! == (int) style).Selected = true);
                await RunTicks(10);
                await Interact();
                await RunTicks(10);
                await Server.WaitAssertion(() =>
                {
                    Assert.That(SEntMan.GetComponent<EntityStorageComponent>(target).Contents.ContainedEntities.Single(), Is.EqualTo(item));
                    Assert.That(SEntMan.HasComponent<LockComponent>(target), Is.EqualTo(secure));
                    if (!secure)
                        return;
                    Assert.That(SEntMan.GetComponent<LockComponent>(target).Locked, Is.EqualTo(locked));
                    Assert.That(SEntMan.GetComponent<AccessReaderComponent>(target).AccessLists.Last().Contains("Captain"));
                });
                await Client.WaitAssertion(() =>
                {
                    var sprite = CEntMan.GetComponent<SpriteComponent>(CTarget!.Value);
                    Assert.That(sprite[StorageVisualLayers.Base].RsiState.Name, Is.EqualTo(body));
                    Assert.That(sprite[StorageVisualLayers.Door].RsiState.Name, Is.EqualTo(body + "_door"));
                    if (secure)
                        Assert.That(sprite[LockVisualLayers.Lock].Color, Is.EqualTo(Color.White));
                });
            }
            await Server.WaitPost(() => SEntMan.System<EntityStorageSystem>().OpenStorage(target));
            var next = secure ? LockerPaintStyle.Engineering : LockerPaintStyle.Tools;
            await Client.WaitPost(() => list.Single(row => (int) row.Metadata! == (int) next).Selected = true);
            await RunTicks(10);
            await Interact();
            await RunTicks(10);
            await Client.WaitAssertion(() => Assert.That(CEntMan.GetComponent<SpriteComponent>(CTarget!.Value)
                [StorageVisualLayers.Door].RsiState.Name, Is.EqualTo(secure ? "eng_secure_open" : "eng_open")));
            await Server.WaitPost(() => SEntMan.System<EntityStorageSystem>().CloseStorage(target));
            await RunTicks(10);
            await Client.WaitAssertion(() => Assert.That(CEntMan.GetComponent<SpriteComponent>(CTarget!.Value)
                [StorageVisualLayers.Door].RsiState.Name, Is.EqualTo(secure ? "eng_secure_door" : "eng_tool_door")));
            await Delete(target);
            if (SEntMan.EntityExists(item))
                await Delete(item);
        }
    }

    [TestCase("CrateMedicalSecure", "medicalcrate_secure")]
    [TestCase("CrateTrashCartJani", "trashcart_jani")]
    public async Task SecureCratesOnlyAcceptSecureStylesEvenWhenUnlocked(string prototype, string original)
    {
        await PlaceInHands("SprayPainter");
        var window = await OpenPainter();
        await ClickControl(window.FindControl<Button>("CratesTab"));
        await RunTicks(10);
        var list = window.FindControl<ItemList>("SpriteList");
        await ClickControl(window.FindControl<CheckBox>("SecureStyles"));
        await RunTicks(10);
        Assert.That(list.Any(row => (int) row.Metadata! == (int) CratePaintStyle.Military), Is.False);
        await Client.WaitPost(() => list.Single(row => (int) row.Metadata! == (int) CratePaintStyle.SecureWeapons).Selected = true);
        await RunTicks(10);
        await SpawnTarget("CrateGenericSteel");
        await Server.WaitPost(() => SEntMan.System<EntityStorageSystem>().OpenStorage(STarget!.Value));
        await RunTicks(10);
        await Interact();
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).CrateStyle, Is.EqualTo(CratePaintStyle.SecureWeapons));
            Assert.That(SEntMan.System<SharedAppearanceSystem>().TryGetData<CratePaintStyle>(STarget!.Value, StorageVisuals.CrateStyle, out _), Is.False);
            Assert.That(SEntMan.GetComponent<EntityStorageComponent>(STarget.Value).Contents.ContainedEntities, Is.Empty);
        });
        await Delete(STarget!.Value);
        await SpawnTarget(prototype);
        var target = STarget!.Value;
        await Server.WaitPost(() => SEntMan.System<LockSystem>().Unlock(target, null));
        await RunTicks(10);
        await Interact();
        await RunTicks(10);
        await Client.WaitAssertion(() =>
        {
            var sprite = CEntMan.GetComponent<SpriteComponent>(CTarget!.Value);
            Assert.That(sprite[StorageVisualLayers.Base].ActualRsi?.Path.ToString(), Does.EndWith("/weapon.rsi"));
            Assert.That(sprite[StorageVisualLayers.Door].ActualRsi?.Path.ToString(), Does.EndWith("/weapon.rsi"));
            Assert.That(sprite[LockVisualLayers.Lock].ActualRsi?.Path.ToString(), Does.EndWith($"/{original}.rsi"));
        });
        await Server.WaitPost(() => Message(new SprayPainterSpritePickedMessage((int) CratePaintStyle.Military)));
        await Interact();
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<LockComponent>(target).Locked, Is.False);
            Assert.That(SEntMan.System<SharedAppearanceSystem>().TryGetData<CratePaintStyle>(target, StorageVisuals.CrateStyle, out var saved));
            Assert.That(saved, Is.EqualTo(CratePaintStyle.SecureWeapons));
        });
    }

    [Test]
    public async Task LockerFiltersRespectWallMountsAndLocks()
    {
        await PlaceInHands("SprayPainter");
        var window = await OpenPainter();
        await ClickControl(window.FindControl<Button>("LockersTab"));
        await RunTicks(10);
        await ClickControl(window.FindControl<CheckBox>("WallStyles"));
        await RunTicks(10);
        var list = window.FindControl<ItemList>("SpriteList");
        foreach (var (id, style, closed, opened, original) in new[]
                 {
                     ("ClosetWall", LockerPaintStyle.WallNitrogen, "n2_door", "n2_open", "generic_door"),
                     ("ClosetWallFire", LockerPaintStyle.WallBlue, "blue_door", "generic_open", "fire_door"),
                     ("LockerWallMedical", LockerPaintStyle.WallChemistry, "chem_door", "med_open", "med_door"),
                     ("LockerWallChemistry", LockerPaintStyle.WallMedical, "med_door", "med_open", "chem_door"),
                 })
        {
            await SpawnTarget(id);
            if (id == "LockerWallMedical")
            {
                await ClickControl(window.FindControl<CheckBox>("SecureStyles"));
                await RunTicks(10);
            }
            await Client.WaitPost(() => list.Single(row => (int) row.Metadata! == (int) style).Selected = true);
            await RunTicks(10);
            await Interact();
            await RunTicks(10);
            var sprite = CEntMan.GetComponent<SpriteComponent>(CTarget!.Value);
            Assert.That(sprite[StorageVisualLayers.Door].RsiState.Name, Is.EqualTo(closed), id);
            await Server.WaitPost(() => SEntMan.System<EntityStorageSystem>().OpenStorage(STarget!.Value));
            await RunTicks(10);
            Assert.That(sprite[StorageVisualLayers.Door].RsiState.Name, Is.EqualTo(opened), id);
            await Server.WaitPost(() => SEntMan.System<EntityStorageSystem>().CloseStorage(STarget!.Value));
            await Client.WaitPost(() => list[0].Selected = true);
            await RunTicks(10);
            await Interact();
            await RunTicks(10);
            Assert.That(sprite[StorageVisualLayers.Door].RsiState.Name, Is.EqualTo(original), id);
            Assert.That(sprite[StorageVisualLayers.Door].Rsi, Is.Null);
            await Delete(STarget!.Value);
        }
        foreach (var (id, style) in new[]
                 {
                     ("ClosetTool", LockerPaintStyle.Security),
                     ("LockerEngineer", LockerPaintStyle.Fire),
                     ("LockerEngineer", LockerPaintStyle.WallMedical),
                     ("ClosetWall", LockerPaintStyle.WallMedical),
                     ("LockerWallMedical", LockerPaintStyle.WallFire),
                 })
        {
            await SpawnTarget(id);
            await Server.WaitPost(() => Message(new SprayPainterSpritePickedMessage((int) style)));
            await Interact();
            await Server.WaitAssertion(() => Assert.That(SEntMan.System<SharedAppearanceSystem>()
                .TryGetData<LockerPaintStyle>(STarget!.Value, StorageVisuals.LockerStyle, out _), Is.False, id));
            await Delete(STarget!.Value);
        }
    }

    [Test]
    public async Task PaintCrateBodyAndLidOnly()
    {
        await PlaceInHands("SprayPainter");
        await SetMode(SprayPainterMode.Crates);
        var paint = Color.FromHex("#35B25846");
        await Server.WaitPost(() =>
        {
            Message(new SprayPainterCustomColorMessage(paint));
            Message(new SprayPainterSpritePickedMessage((int) CratePaintStyle.Medical));
            Message(new SprayPainterSpritePickedMessage(257));
            Message(new SprayPainterSpritePickedMessage(-1));
            Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).CrateStyle, Is.EqualTo(CratePaintStyle.Medical));
        });
        const string bitrun = "BitrunMapStructureClosetCrate";
        const string filled = "CrateEmergencyInflatablewall";
        foreach (var id in new[] { "CrateGenericSteel", "CrateWood", bitrun, filled, "CrateSecure", "CrateRadiation", "LockerSteel" })
        {
            await SpawnTarget(id);
            var allowed = id is not ("CrateRadiation" or "LockerSteel" or "CrateSecure");
            var opened = id == "CrateWood" || id == bitrun;
            var locked = false;
            await Server.WaitPost(() =>
            {
                if (opened)
                    SEntMan.System<EntityStorageSystem>().OpenStorage(STarget!.Value);
                if (SEntMan.TryGetComponent<LockComponent>(STarget!.Value, out var itemLock))
                    locked = itemLock.Locked;
            });
            await RunTicks(10);
            Robust.Client.Graphics.RSI? originalLid = null;
            if (id == bitrun)
            {
                await Client.WaitAssertion(() =>
                {
                    originalLid = CEntMan.GetComponent<SpriteComponent>(CTarget!.Value)[StorageVisualLayers.Door].Rsi;
                    Assert.That(originalLid, Is.Not.Null);
                });
            }

            await Interact();
            await RunTicks(10);
            await Server.WaitAssertion(() =>
            {
                var target = STarget!.Value;
                var storage = SEntMan.GetComponent<EntityStorageComponent>(target);
                Assert.That(storage.Open, Is.EqualTo(opened));
                if (id == filled)
                    Assert.That(SEntMan.GetComponent<MetaDataComponent>(storage.Contents.ContainedEntities.Single()).EntityPrototype!.ID,
                        Is.EqualTo("BoxInflatable"));
                else
                    Assert.That(storage.Contents.ContainedEntities, Is.Empty);
                if (SEntMan.TryGetComponent<LockComponent>(target, out var itemLock))
                    Assert.That(itemLock.Locked, Is.EqualTo(locked));
                var painted = SEntMan.System<SharedAppearanceSystem>().TryGetData<Color>(target, StorageVisuals.CratePaint, out var color);
                Assert.That(painted, Is.EqualTo(allowed), id);
                if (allowed)
                    Assert.That(color, Is.EqualTo(paint.WithAlpha(1f)));
                Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).CrateColor, Is.EqualTo(paint));
            });
            if (allowed)
            {
                await Client.WaitAssertion(() =>
                {
                    var target = CTarget!.Value;
                    var sprite = CEntMan.GetComponent<SpriteComponent>(target);
                    foreach (var key in new[] { StorageVisualLayers.Base, StorageVisualLayers.Door })
                    {
                        Assert.That(CEntMan.System<SpriteSystem>().LayerMapTryGet((target, sprite), key, out var layer, false));
                        Assert.That(sprite[layer].Color, Is.EqualTo(paint.WithAlpha(1f)));
                        Assert.That(sprite[layer].Rsi?.Path.ToString(), Does.EndWith("medical.rsi"));
                    }
                });
            }
            if (opened)
            {
                await Server.WaitPost(() =>
                {
                    SEntMan.System<EntityStorageSystem>().CloseStorage(STarget!.Value);
                    Message(new SprayPainterSpritePickedMessage((int) CratePaintStyle.Original));
                });
                await RunTicks(10);
                await Client.WaitAssertion(() =>
                    Assert.That(CEntMan.GetComponent<SpriteComponent>(CTarget!.Value)[StorageVisualLayers.Door].Rsi?.Path.ToString(),
                        Does.EndWith("medical.rsi")));
                await Interact();
                await RunTicks(10);
                await Client.WaitAssertion(() =>
                {
                    var sprite = CEntMan.GetComponent<SpriteComponent>(CTarget!.Value);
                    Assert.That(sprite[StorageVisualLayers.Base].Rsi, Is.Null);
                    if (id == bitrun)
                        Assert.That(sprite[StorageVisualLayers.Door].Rsi, Is.SameAs(originalLid));
                    else
                        Assert.That(sprite[StorageVisualLayers.Door].Rsi, Is.Null);
                });
                if (id == bitrun)
                {
                    await Server.WaitPost(() => SEntMan.System<EntityStorageSystem>().OpenStorage(STarget!.Value));
                    await RunTicks(10);
                    await Client.WaitAssertion(() =>
                    {
                        var lid = CEntMan.GetComponent<SpriteComponent>(CTarget!.Value)[StorageVisualLayers.Door];
                        Assert.That(lid.ActualRsi, Is.SameAs(originalLid));
                        Assert.That(lid.RsiState.Name, Is.EqualTo("open"));
                    });
                }
                await Server.WaitPost(() => Message(new SprayPainterSpritePickedMessage((int) CratePaintStyle.Medical)));
            }
            await Delete(STarget!.Value);
        }
    }

    [Test]
    public async Task ErasingPlaysOneSprayOnlyWhenSomethingWasRemoved()
    {
        await PlaceInHands("SprayPainter");
        await SpawnTarget("CrateGenericSteel");
        await ToggleEraser();
        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            var at = Transform.WithEntityId(coords, MapData.Grid).Offset(new Vector2(-.5f));
            var decals = SEntMan.System<DecalSystem>();
            Assert.That(decals.TryAddDecal("heart", at, out _, Color.Red, cleanable: true));
            Assert.That(decals.TryAddDecal("star", at, out _, Color.Blue, cleanable: true));
            int Sprays() => SEntMan.EntityQuery<AudioComponent>().Count(a => a.FileName == "/Audio/Effects/spray2.ogg");
            void Erase() => SEntMan.EventBus.RaiseLocalEvent(Painter,
                new BeforeRangedInteractEvent(SPlayer, Painter, STarget, coords, true));

            var before = Sprays();
            Erase();
            Assert.That(decals.GetDecalsInRange(MapData.Grid, at.Position), Is.Empty);
            Assert.That(Sprays(), Is.EqualTo(before + 1));
            Erase();
            Assert.That(Sprays(), Is.EqualTo(before + 1));
        });
    }

    [Test]
    public async Task EraseWithoutOpeningDecals()
    {
        await PlaceInHands("SprayPainter");
        await SpawnTarget("CrateGenericSteel");
        // Replaying an older world click must not send another hand action.
        await Client.WaitPost(() =>
        {
            var key = InputManager.NetworkBindMap.KeyFunctionID(ContentKeyFunctions.AltActivateItemInWorld);
            InputSystem.PredictInputCommand(new ClientFullInputCmdMessage(CTiming.CurTick, CTiming.TickFraction, key)
            {
                State = BoundKeyState.Down,
                Coordinates = CEntMan.GetCoordinates(TargetCoords),
            });
        });
        await RunTicks(5);
        Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).Erasing, Is.False);

        // The keyboard alternative action uses the held painter, even with no target or a crate under the cursor.
        await PressKey(ContentKeyFunctions.AltActivateItemInWorld, cursorEntity: NetEntity.Invalid);
        await RunTicks(5);
        Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).Erasing, Is.True);
        await PressKey(ContentKeyFunctions.AltActivateItemInWorld);
        await RunTicks(5);
        Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).Erasing, Is.False);
        Assert.That(TryFindWindow<SprayPainterWindow>(out _), Is.False);
        foreach (var mode in new[] { SprayPainterMode.Airlocks, SprayPainterMode.Pipes, SprayPainterMode.Lockers, SprayPainterMode.Crates })
        {
            if (mode != SprayPainterMode.Airlocks)
                await SetMode(mode);
            await Server.WaitPost(() =>
            {
                var at = Transform.WithEntityId(SEntMan.GetCoordinates(TargetCoords), MapData.Grid).Offset(new Vector2(-.5f));
                var decals = SEntMan.System<DecalSystem>();
                Assert.That(decals.TryAddDecal("heart", at, out _, Color.Red, cleanable: true));
                if (mode == SprayPainterMode.Airlocks)
                    Assert.That(decals.TryAddDecal("star", at, out _, Color.Blue, cleanable: false));
            });
            await ToggleEraser();
            await Interact();
            await Server.WaitAssertion(() =>
            {
                var at = Transform.WithEntityId(SEntMan.GetCoordinates(TargetCoords), MapData.Grid).Offset(new Vector2(-.5f));
                var remaining = SEntMan.System<DecalSystem>().GetDecalsInRange(MapData.Grid, at.Position);
                Assert.That(remaining.Single().Decal.Id, Is.EqualTo("star"));
                Assert.That(SEntMan.System<SharedAppearanceSystem>().TryGetData<Color>(STarget!.Value, StorageVisuals.CratePaint, out _), Is.False);
                Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).Erasing);
            });
            await Server.WaitAssertion(() =>
            {
                var verbs = SEntMan.System<SharedVerbSystem>();
                var turnOff = verbs.GetLocalVerbs(Painter, SPlayer, typeof(AlternativeVerb))
                    .Single(v => v.Text == Loc.GetString("spray-painter-eraser-disable"));
                var clicks = SwitchCount(.8f);
                verbs.ExecuteVerb(turnOff, SPlayer, Painter);
                Message(new SprayPainterEraserMessage(false));
                Assert.That(SwitchCount(.8f), Is.EqualTo(clicks + 1));
                var painter = SEntMan.GetComponent<SprayPainterComponent>(Painter);
                Assert.That(painter.Mode, Is.EqualTo(mode));
                Assert.That(painter.Erasing, Is.False);
            });
        }
        await Interact();
        await Server.WaitAssertion(() => Assert.That(SEntMan.System<SharedAppearanceSystem>()
            .TryGetData<Color>(STarget!.Value, StorageVisuals.CratePaint, out _)));
    }

    [TestCase(true, 0)]
    [TestCase(false, 0)]
    [TestCase(true, 90)]
    [TestCase(false, 90)]
    public async Task DrawingUsesSavedDecalSettingsAndAlwaysCreatesCleanableDecals(bool mapRelativeClick, int gridRotation)
    {
        await Server.WaitPost(() =>
        {
            var target = Transform.WithEntityId(SEntMan.GetCoordinates(TargetCoords), MapData.Grid).Offset(new Vector2(.1f, .1f));
            var player = Transform.WithEntityId(SEntMan.GetCoordinates(PlayerCoords), MapData.Grid);
            Transform.SetCoordinates(SPlayer, player);
            Transform.SetLocalRotation(MapData.Grid, Angle.FromDegrees(gridRotation));
            TargetCoords = SEntMan.GetNetCoordinates(mapRelativeClick
                ? Transform.WithEntityId(target, MapData.MapUid) : target);
        });
        await PlaceInHands("SprayPainter");
        await SetMode(SprayPainterMode.Decals);
        await Server.WaitAssertion(() =>
        {
            Message(new SprayPainterDecalSettingsMessage(
                new Decal(Vector2.Zero, "heart", Color.Purple, Angle.FromDegrees(45), 3, false), false));
            var selected = SEntMan.GetComponent<SprayPainterComponent>(Painter);
            Assert.That(selected.Mode, Is.EqualTo(SprayPainterMode.Decals));
            Assert.That(selected.DecalId, Is.EqualTo("heart"));
        });
        await Interact();
        await Server.WaitAssertion(() =>
        {
            var position = Transform.WithEntityId(SEntMan.GetCoordinates(TargetCoords), MapData.Grid);
            var drawn = SEntMan.System<DecalSystem>().GetDecalsInRange(MapData.Grid, position.Position)
                .Where(entry => entry.Decal.Id == "heart").ToArray();
            Assert.That(drawn.Length, Is.EqualTo(1), "The real floor click must place exactly one selected decal");
            var decal = drawn.Single().Decal;
            Assert.That(decal.Color, Is.EqualTo(Color.Purple));
            Assert.That(decal.Angle.Degrees, Is.EqualTo(45).Within(0.01));
            Assert.That(decal.ZIndex, Is.EqualTo(3));
            Assert.That(decal.Cleanable, Is.True, "The client cannot create permanent decals with a spray painter");
            Assert.That((decal.Coordinates - position.Position + new Vector2(.5f, .5f)).Length(), Is.LessThan(.001f),
                "The decal offset must use the rotated grid's local axes");
        });
        await ToggleEraser();
        await Interact();
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).Erasing);
            var at = Transform.WithEntityId(SEntMan.GetCoordinates(TargetCoords), MapData.Grid);
            Assert.That(SEntMan.System<DecalSystem>().GetDecalsInRange(MapData.Grid, at.Position)
                .Any(x => x.Decal.Id == "heart"), Is.False);
        });
        await ToggleEraser();
        await Server.WaitAssertion(() => Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).Erasing, Is.False));
    }

    [Test]
    public async Task ReachableMapRelativeSpaceClickCannotCreateADecal()
    {
        await PlaceInHands("SprayPainter");
        await SetMode(SprayPainterMode.Decals);
        var initial = 0;
        await Server.WaitAssertion(() =>
        {
            initial = SEntMan.GetComponent<DecalGridComponent>(MapData.Grid).DecalIndex.Count;
            var space = new EntityCoordinates(MapData.Grid, 1.5f, -.5f);
            Assert.That(MapSystem.TryFindGridAt(Transform.ToMapCoordinates(space), out _, out _), Is.False);
            TargetCoords = SEntMan.GetNetCoordinates(Transform.WithEntityId(space, MapData.MapUid));
            Assert.That(InteractSys.InRangeUnobstructed(SPlayer, SEntMan.GetCoordinates(TargetCoords)), Is.True);
        });
        await Interact();
        await Server.WaitAssertion(() =>
            Assert.That(SEntMan.GetComponent<DecalGridComponent>(MapData.Grid).DecalIndex.Count, Is.EqualTo(initial)));
    }

    [Test]
    public async Task PreviewPlacementRequiresHeldToolReachAndValidSelection()
    {
        await PlaceInHands("SprayPainter");
        await SetMode(SprayPainterMode.Decals);
        await Server.WaitAssertion(() =>
        {
            var decals = SEntMan.System<DecalSystem>();
            var initial = SEntMan.GetComponent<DecalGridComponent>(MapData.Grid).DecalIndex.Count;
            var at = Transform.WithEntityId(SEntMan.GetCoordinates(TargetCoords), MapData.Grid).Offset(new Vector2(-.5f, -.5f));
            var decal = new Decal(at.Position, "heart", Color.Blue, Angle.Zero, 0, false);
            Message(new SprayPainterPlaceDecalMessage(SEntMan.GetNetCoordinates(at), decal));
            Assert.That(SEntMan.GetComponent<DecalGridComponent>(MapData.Grid).DecalIndex.Count, Is.EqualTo(initial + 1));
            var drawn = decals.GetDecalsInRange(MapData.Grid, at.Position).Single(x => x.Decal.Id == "heart").Decal;
            Assert.That(drawn.Cleanable, Is.True);

            Message(new SprayPainterPlaceDecalMessage(SEntMan.GetNetCoordinates(new EntityCoordinates(MapData.Grid, 50, 50)), decal));
            Message(new SprayPainterPlaceDecalMessage(SEntMan.GetNetCoordinates(at), decal.WithId("does-not-exist")));
            Message(new SprayPainterPlaceDecalMessage(SEntMan.GetNetCoordinates(at), decal.WithZIndex(int.MaxValue)));
            Message(new SprayPainterPlaceDecalMessage(SEntMan.GetNetCoordinates(at), decal.WithColor(new Color(float.NaN, 0, 0))));
            var unheld = SEntMan.SpawnEntity("SprayPainter", MapData.GridCoords);
            SEntMan.GetComponent<SprayPainterComponent>(unheld).Mode = SprayPainterMode.Decals;
            Message(new SprayPainterPlaceDecalMessage(SEntMan.GetNetCoordinates(at), decal), unheld);
            Assert.That(SEntMan.GetComponent<DecalGridComponent>(MapData.Grid).DecalIndex.Count, Is.EqualTo(initial + 1));

            foreach (var id in new[] { "WarnEnd", "BitrunMapDecalEffectDecalCleanableBloodStateFloor1" })
            {
                var selected = decal.WithId(id);
                Message(new SprayPainterDecalSettingsMessage(selected, false));
                Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).DecalId, Is.EqualTo(id));
                Message(new SprayPainterPlaceDecalMessage(SEntMan.GetNetCoordinates(at), selected));
                Assert.That(decals.GetDecalsInRange(MapData.Grid, at.Position)
                    .Single(entry => entry.Decal.Id == id).Decal.Cleanable, Is.True);
            }
        });
    }

    private int SwitchCount(float pitch) => SEntMan.EntityQuery<AudioComponent>().Count(a =>
        a.FileName == "/Audio/Machines/quickbeep.ogg" && a.Params.Pitch == pitch && a.ExcludedEntity == SPlayer);

    private async Task ToggleEraser()
    {
        await Server.WaitAssertion(() =>
        {
            var pitch = SEntMan.GetComponent<SprayPainterComponent>(Painter).Erasing ? .8f : 1.2f;
            var clicks = SwitchCount(pitch);
            Assert.That(InteractSys.AltInteract(SPlayer, Painter));
            Assert.That(SwitchCount(pitch), Is.EqualTo(clicks + 1));
        });
        await RunTicks(5);
    }

    private async Task<SprayPainterWindow> OpenPainter()
    {
        await PressKey(ContentKeyFunctions.UseItemInHand);
        await RunTicks(10);
        return GetWindow<SprayPainterWindow>();
    }

    [Test]
    public async Task PickVisibleStencilPixels()
    {
        await PlaceInHands("SprayPainter");
        await SetMode(SprayPainterMode.Decals);
        var green = Color.FromHex("#87EC93FF");
        var purple = Color.FromHex("#AC53E68D");
        EntityCoordinates origin = default;
        await Server.WaitAssertion(() =>
        {
            origin = Transform.WithEntityId(SEntMan.GetCoordinates(TargetCoords), MapData.Grid).Offset(new Vector2(-.5f));
            var decals = SEntMan.System<DecalSystem>();
            var right = origin.Offset(new Vector2(12 / 32f, 0));
            Assert.That(decals.TryAddDecal("StencilNumber0", origin, out _, Color.White));
            Assert.That(decals.TryAddDecal("StencilNumber0", origin.Offset(new Vector2(6 / 32f, 0)), out _, purple));
            Assert.That(decals.TryAddDecal("StencilNumber0", right, out _, green));
            Assert.That(decals.TryAddDecal("StencilNumber0", right, out _, Color.Red, zIndex: -1));
            Assert.That(decals.TryAddDecal("StencilNumber0", right, out _, Color.Red.WithAlpha(0f), zIndex: 5));
            Assert.That(decals.TryAddDecal("StencilNumber0", right, out _, Color.Orange, Angle.FromDegrees(90), 3));
        });

        var window = await OpenPainter();
        var snap = window.FindControl<CheckBox>("EnableSnap");
        if (snap.Pressed)
            await ClickControl(snap);

        async Task Pick(float x, float y, Color expected)
        {
            var point = SEntMan.GetNetCoordinates(origin.Offset(new Vector2(x, 32 - y) / 32));
            await ClickControl(window.FindControl<Button>("Eyedropper"));
            await PressKey(EngineKeyFunctions.Use, coordinates: point);
            await RunTicks(5);
            Assert.That(window.FindControl<ColorSelectorSliders>("DecalColor").Color, Is.EqualTo(expected));
            await Server.WaitAssertion(() =>
                Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).DecalColor, Is.EqualTo(expected)));
        }

        await Pick(19.5f, 15.5f, green);
        await Pick(13.5f, 15.5f, purple);
        await Pick(10.5f, 15.5f, purple); // Transparent gap keeps the previous sample.
        await Pick(6.5f, 15.5f, Color.White);
        await Pick(27.5f, 7.5f, Color.Orange);
    }

    [Test]
    public async Task SampleAndPlaceFromHeldPainter()
    {
        await PlaceInHands("SprayPainter");
        await SetMode(SprayPainterMode.Decals);
        var sample = Color.FromHex("#2568B98D");
        var initial = 0;
        await Server.WaitAssertion(() =>
        {
            var at = Transform.WithEntityId(SEntMan.GetCoordinates(TargetCoords), MapData.Grid).Offset(new Vector2(-.5f));
            Server.ResolveDependency<Content.Server.Administration.Managers.IAdminManager>().DeAdmin(ServerSession);
            SEntMan.System<Content.Server.Sandbox.SandboxSystem>().IsSandboxEnabled = false;
            var decals = SEntMan.System<DecalSystem>();
            Assert.That(decals.TryAddDecal("heart", at, out _, Color.Red, zIndex: 1, cleanable: true));
            Assert.That(decals.TryAddDecal("WarnEnd", at, out _, sample, Angle.FromDegrees(45), 2, true));
            Assert.That(decals.TryAddDecal("star", at, out _, Color.Blue, zIndex: 1));
            initial = SEntMan.GetComponent<DecalGridComponent>(MapData.Grid).DecalIndex.Count;
        });

        var window = await OpenPainter();
        var tool = Client.ResolveDependency<IDecalPlacementManager>();
        var button = window.FindControl<Button>("Eyedropper");
        var name = window.FindControl<Label>("DecalName");
        var color = window.FindControl<ColorSelectorSliders>("DecalColor");
        var grid = window.FindControl<GridContainer>("Grid");
        await Client.WaitAssertion(() =>
        {
            Assert.That(CEntMan.System<Content.Client.Sandbox.SandboxSystem>().SandboxAllowed, Is.False);
            Assert.That(TryFindWindow<DecalPlacerWindow>(out _), Is.False);
            window.FindControl<LineEdit>("Search").SetText("heart", true);
        });
        await RunTicks(2);
        await ClickControl(grid.GetChild(0).GetChild(0));
        Assert.That(name.Text, Is.EqualTo("heart"));
        await PressKey(EngineKeyFunctions.UseSecondary);
        await RunTicks(5);
        await Server.WaitAssertion(() =>
            Assert.That(SEntMan.GetComponent<DecalGridComponent>(MapData.Grid).DecalIndex.Count, Is.EqualTo(initial)));
        await ClickControl(button);
        Assert.That(tool.EyedropperActive, Is.True);
        Assert.That(button.Modulate, Is.EqualTo(Color.Gold));
        await Client.WaitAssertion(() =>
        {
            var key = InputManager.NetworkBindMap.KeyFunctionID(EngineKeyFunctions.Use);
            InputSystem.PredictInputCommand(new ClientFullInputCmdMessage(CTiming.CurTick, CTiming.TickFraction, key)
            {
                State = BoundKeyState.Down,
                Coordinates = CEntMan.GetCoordinates(TargetCoords),
            });
            Assert.That(tool.EyedropperActive, Is.True);
        });
        await PressKey(EngineKeyFunctions.UseSecondary);
        Assert.That(tool.EyedropperActive, Is.False);
        await ClickControl(button);
        await PressKey(EngineKeyFunctions.Use, coordinates: PlayerCoords);
        Assert.That(tool.EyedropperActive, Is.False);
        Assert.That(color.Color, Is.EqualTo(Color.White));
        await ClickControl(button);
        // The middle of WarnEnd is transparent. Click its rotated right stripe.
        await PressKey(EngineKeyFunctions.Use, coordinates: new NetCoordinates(TargetCoords.NetEntity,
            TargetCoords.Position + new Vector2(0.25f)));
        Assert.That(tool.EyedropperActive, Is.False);
        Assert.That(window.FindControl<BoxContainer>("DecalPanel").Visible, Is.True);
        Assert.That(color.Color, Is.EqualTo(sample));
        Assert.That(window.FindControl<TextureRect>("Preview").Modulate, Is.EqualTo(sample));
        Assert.That(name.Text, Is.EqualTo("heart"));
        await RunTicks(10);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<DecalGridComponent>(MapData.Grid).DecalIndex.Count, Is.EqualTo(initial));
            Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).DecalColor, Is.EqualTo(sample));
        });
        await PressKey(EngineKeyFunctions.Use);
        await RunTicks(10);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<DecalGridComponent>(MapData.Grid).DecalIndex.Count, Is.EqualTo(initial + 1));
            var at = Transform.WithEntityId(SEntMan.GetCoordinates(TargetCoords), MapData.Grid);
            var drawn = SEntMan.System<DecalSystem>().GetDecalsInRange(MapData.Grid, at.Position);
            Assert.That(drawn.Single(x => x.Decal.ZIndex == 0).Decal.Color, Is.EqualTo(sample));
            Assert.That(drawn.Single(x => x.Decal.Id == "WarnEnd").Decal.Color, Is.EqualTo(sample));
        });

        await ClickControl(button);
        await Client.WaitPost(window.Close);
        await RunTicks(10);
        Assert.That(tool.EyedropperActive, Is.False);
        window = await OpenPainter();
        Assert.That(window.FindControl<Label>("DecalName").Text, Is.EqualTo("heart"));
        Assert.That(window.FindControl<ColorSelectorSliders>("DecalColor").Color, Is.EqualTo(sample));
        Assert.That(window.FindControl<ScrollContainer>("WindowScroll").Visible, Is.True);
        await PressKey(ContentKeyFunctions.EditorCopyDecalStack);
        Assert.That(tool.Stamp.Count, Is.EqualTo(4));
        Assert.That(tool.Stamp.Any(item => item.Decal.Id == "WarnEnd"), Is.True);
        await PressKey(EngineKeyFunctions.UseSecondary);
        Assert.That(tool.Stamping, Is.False);
        await PressKey(ContentKeyFunctions.EditorCopyDecal);
        Assert.That(window.FindControl<Label>("DecalName").Text, Is.EqualTo("WarnEnd"));
        Assert.That(window.FindControl<SpinBox>("Depth").Value, Is.EqualTo(2));
        Assert.That(CEntMan.System<DecalPlacementSystem>().GetActiveDecal().Angle.Degrees, Is.EqualTo(45).Within(.01));
        await ClickControl(window.FindControl<Button>("Eyedropper"));
        await ClickControl(window.FindControl<Button>("Eraser"));
        await RunTicks(10);
        Assert.That(tool.EyedropperActive, Is.False);
        Assert.That(window.FindControl<Button>("Eyedropper").Disabled, Is.True);
        await PressKey(EngineKeyFunctions.UseSecondary);
        await RunTicks(5);
        await Server.WaitAssertion(() =>
            Assert.That(SEntMan.GetComponent<DecalGridComponent>(MapData.Grid).DecalIndex.Count, Is.EqualTo(initial + 1)));
        await PressKey(EngineKeyFunctions.Use);
        await RunTicks(10);
        await Server.WaitAssertion(() =>
        {
            var at = Transform.WithEntityId(SEntMan.GetCoordinates(TargetCoords), MapData.Grid);
            var stack = SEntMan.System<DecalSystem>().GetDecalsInRange(MapData.Grid, at.Position);
            Assert.That(stack.Single().Decal.Id, Is.EqualTo("star"));
        });
        var size = window.Size;
        var position = window.Position;
        await ClickControl(window.FindControl<Button>("PipesTab"));
        await RunTicks(10);
        Assert.That(window.FindControl<BoxContainer>("StandardPanel").Visible, Is.True);
        Assert.That(window.Size, Is.EqualTo(size));
        Assert.That(window.Position, Is.EqualTo(position));
        await ClickControl(window.FindControl<Button>("DecalsTab"));
        await RunTicks(10);
        Assert.That(window.FindControl<Button>("Eyedropper").Disabled, Is.False);
        await ClickControl(window.FindControl<Button>("Eyedropper"));
        Assert.That(tool.EyedropperActive, Is.True);
        await Drop();
        await RunTicks(10);
        Assert.That(tool.EyedropperActive, Is.False);
        Assert.That(window.IsOpen, Is.False);
    }

    [Test]
    public async Task StencilsAndNamedColorsSurviveTabChanges()
    {
        await PlaceInHands("SprayPainter");
        var window = await OpenPainter();
        var styles = window.FindControl<ItemList>("SpriteList");
        var colors = window.FindControl<ItemList>("ColorList");
        Assert.That(colors.Visible, Is.False);
        Assert.That(styles.Count, Is.Positive);
        await ClickControl(window.FindControl<Button>("PipesTab"));
        await RunTicks(10);
        Assert.That(colors.Visible, Is.True);
        Assert.That(colors.Count, Is.Positive);
        await ClickControl(window.FindControl<Button>("DecalsTab"));
        await RunTicks(10);
        var angle = SEntMan.GetComponent<SprayPainterComponent>(Painter).DecalRotation;
        await ClickControl(window.FindControl<Button>("TurnPlus"));
        await RunTicks(5);
        Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).DecalRotation, Is.EqualTo(angle + 90).Within(.01));
        await ClickControl(window.FindControl<Button>("TurnMinus"));
        await RunTicks(5);
        Assert.That(SEntMan.GetComponent<SprayPainterComponent>(Painter).DecalRotation, Is.EqualTo(angle).Within(.01));
        await ClickControl(window.FindControl<Button>("Stencils"));
        var search = window.FindControl<LineEdit>("Search");
        var grid = window.FindControl<GridContainer>("Grid");
        var swatches = window.FindControl<BoxContainer>("Swatches");
        var tool = Client.ResolveDependency<IDecalPlacementManager>();
        var presets = window.FindControl<BoxContainer>("QuickColors");
        Assert.That(presets.ChildCount, Is.EqualTo(12));
        var preset = Color.FromHex("#33E1BE");
        await ClickControl(presets.GetChild(7));
        Assert.That(window.FindControl<ColorSelectorSliders>("DecalColor").Color, Is.EqualTo(preset));
        Assert.That(tool.Contains(preset), Is.False);
        try
        {
            await ClickControl(swatches.GetChild(0));
            await ClickControl(swatches.GetChild(1));
            Assert.That(tool.Colors.Count(c => c == preset), Is.EqualTo(1));
        }
        finally
        {
            await Client.WaitPost(() =>
            {
                if (tool.Contains(preset))
                    tool.Toggle(preset);
            });
        }
        var color = Color.FromHex("#2965938D");
        await Client.WaitAssertion(() =>
        {
            Assert.That(grid.ChildCount, Is.EqualTo(79));
            foreach (var width in new[] { 985, 670 })
            {
                var size = new Vector2(width, 520);
                window.SetSize = size;
                window.Measure(size);
                window.Arrange(UIBox2.FromDimensions(window.Position, size));
                Assert.That(grid.Columns, Is.EqualTo(width == 985 ? 14 : 7));
                Assert.That(grid.GetChild(78).Width, Is.EqualTo(40).Within(1));
            }
            foreach (var (symbol, id) in new[] { ("+", "StencilSymbolPlus"), ("A", "StencilLetterA"), ("ё", "StencilCyrillic07") })
            {
                search.SetText(symbol, true);
                Assert.That(grid.GetChild(0).GetChild(0).Name, Is.EqualTo(id));
            }
            Assert.That(swatches.ChildCount, Is.EqualTo(8));
            Assert.That(tool.Contains(color), Is.False);
            tool.Toggle(color);
        });
        try
        {
            await RunTicks(1);
            var slot = swatches.GetChild(0);
            var position = slot.GlobalPixelPosition;
            await ClickControl(slot, EngineKeyFunctions.UIRightClick);
            Assert.That(slot.GlobalPixelPosition, Is.EqualTo(position));
            Assert.That(window.FindControl<BoxContainer>("RenameRow").Visible, Is.True);
            await Client.WaitPost(() => window.FindControl<LineEdit>("FavoriteName").Text = "Lagoon");
            var save = window.FindControl<Button>("SaveName");
            Assert.That(save.Width, Is.Positive);
            await ClickControl(save);
            Assert.That(window.FindControl<BoxContainer>("RenameRow").Visible, Is.False);
            Assert.That(swatches.GetChild(0).ToolTip, Does.Contain("Lagoon").And.Contain(color.ToHex()));
            var filter = window.FindControl<LineEdit>("FavoriteSearch");
            var more = window.FindControl<Button>("LaterColors");
            var extras = Enumerable.Range(1, 8).Select(i => new Color((byte)i, (byte)31, (byte)82)).ToArray();
            try
            {
                await Client.WaitPost(() =>
                {
                    foreach (var extra in extras)
                        tool.Toggle(extra);
                });
                await RunTicks(2);
                Assert.That(more.Visible && !more.Disabled);
                var header = window.FindControl<ScrollContainer>("HeaderScroll");
                var normalSize = window.SetSize;
                var normalMin = window.MinSize;
                await Client.WaitPost(() =>
                {
                    // Lay out the whole window, including its real margins and localized text.
                    window.MinWidth = 320;
                    window.SetSize = new Vector2(320, normalSize.Y);
                });
                await RunTicks(2);

                void CheckNarrowHeader(params Control[] controls)
                {
                    Assert.That(window.Width, Is.EqualTo(320).Within(1));
                    Assert.That(header.Width, Is.InRange(1f, window.Width));
                    header.SetScrollValue(new Vector2(1000, 0));
                    header.Arrange(UIBox2.FromDimensions(header.Position, header.Size));
                    Assert.That(header.HScroll, Is.Positive);
                    foreach (var control in controls)
                    {
                        TestContext.Out.WriteLine($"{control.Name} width {control.Width}, header {header.Width}, scroll {header.HScroll}");
                        Assert.That(control.VisibleInTree, Is.True, control.Name!);
                        Assert.That(control.Width, Is.Positive, control.Name!);
                        Assert.That(control.GlobalPosition.X, Is.GreaterThanOrEqualTo(header.GlobalPosition.X), control.Name!);
                        Assert.That(control.GlobalPosition.X + control.Width,
                            Is.LessThanOrEqualTo(header.GlobalPosition.X + header.Width + 1), control.Name!);
                    }
                }

                await Client.WaitAssertion(() =>
                {
                    CheckNarrowHeader(filter);
                    header.SetScrollValue(Vector2.Zero);
                });
                await RunTicks(1);
                await ClickControl(slot, EngineKeyFunctions.UIRightClick);
                await Client.WaitAssertion(() =>
                {
                    Assert.That(save.Text, Is.EqualTo(Loc.GetString("spray-painter-save-name")));
                    CheckNarrowHeader(window.FindControl<LineEdit>("FavoriteName"), save);
                    Assert.That(save.Width, Is.GreaterThanOrEqualTo(save.DesiredSize.X - 1), save.Text!);
                });
                await ClickControl(save);
                await Client.WaitPost(() =>
                {
                    header.SetScrollValue(Vector2.Zero);
                    window.MinSize = normalMin;
                    window.SetSize = normalSize;
                });
                await RunTicks(2);
                await ClickControl(more);
                Assert.That(swatches.GetChild(0).ToolTip, Does.Contain("Lagoon"));
                await ClickControl(window.FindControl<Button>("EarlierColors"));
                Assert.That(swatches.GetChild(0).ToolTip, Does.Contain(extras[^1].ToHex()));
                await Client.WaitAssertion(() =>
                {
                    filter.SetText("missing", true);
                    Assert.That(window.FindControl<Label>("NoMatches").Visible);
                    filter.SetText("65938d", true);
                    Assert.That(swatches.GetChild(0).ToolTip, Does.Contain(color.ToHex()));
                    filter.SetText(" AGoo ", true);
                    Assert.That(swatches.GetChild(0).ToolTip, Does.Contain("Lagoon"));
                    Assert.That(swatches.GetChild(1).Visible, Is.False);
                    Assert.That(search.Text, Is.EqualTo("ё"));
                });
            }
            finally
            {
                await Client.WaitPost(() =>
                {
                    foreach (var extra in extras)
                        if (tool.Contains(extra))
                            tool.Toggle(extra);
                });
            }
            await RunTicks(2);
            await ClickControl(swatches.GetChild(0));
            await RunTicks(10);
            await ClickControl(window.FindControl<Button>("CratesTab"));
            await RunTicks(10);
            Assert.That(colors.Visible, Is.False);
            Assert.That(filter.Text, Is.EqualTo(" AGoo "));
            await ClickControl(window.FindControl<Button>("ClearColors"));
            Assert.That(filter.Text, Is.Empty);
            Assert.That(styles.Count, Is.EqualTo(Enum.GetValues<CratePaintStyle>().Count(style => style.Group() == StoragePaintGroup.Regular)));
            await Client.WaitPost(() => styles[(int) CratePaintStyle.Science].Selected = true);
            await ClickControl(swatches.GetChild(0));
            await RunTicks(10);
            await Server.WaitAssertion(() =>
            {
                var painter = SEntMan.GetComponent<SprayPainterComponent>(Painter);
                Assert.That(painter.CrateColor, Is.EqualTo(color));
                Assert.That(painter.CrateStyle, Is.EqualTo(CratePaintStyle.Science));
                Assert.That(painter.DecalColor, Is.EqualTo(color));
            });
            await ClickControl(window.FindControl<Button>("DecalsTab"));
            await RunTicks(10);
            Assert.That(search.Text, Is.EqualTo("ё"));
            Assert.That(window.FindControl<Button>("Stencils").Pressed);
        }
        finally
        {
            await Client.WaitPost(() => tool.Toggle(color));
        }
    }

    [Test]
    public async Task CatalogFitsAtSupportedScales()
    {
        await PlaceInHands("SprayPainter");
        await SetMode(SprayPainterMode.Decals);
        var window = await OpenPainter();
        await ClickControl(window.FindControl<Button>("ShowPalette"));
        await Client.WaitAssertion(() =>
        {
            var palette = window.FindControl<PaletteColorList>("Colors");
            Assert.That(palette.Visible, Is.True);
            Assert.That(TryFindWindow<PaletteColorPicker>(out _), Is.False);
            var palettes = palette.FindControl<OptionButton>("Palettes");
            var count = Client.ResolveDependency<IPrototypeManager>().EnumeratePrototypes<ColorPalettePrototype>()
                .Count(p => !p.Hidden);
            Assert.That(palettes.ItemCount, Is.EqualTo(count + 1));
            palettes.Select(count);
            Assert.That(palettes.SelectedMetadata, Is.Not.InstanceOf<ColorPalettePrototype>());
            Assert.That(Loc.GetString("decal-window-favorites"), Is.Not.EqualTo("decal-window-favorites"));
            palettes.Select(0);
            var expected = (Color) palette.PaletteList[0].Metadata!;
            palette.PaletteList[0].Selected = true;
            Assert.That(window.FindControl<ColorSelectorSliders>("DecalColor").Color, Is.EqualTo(expected));
            Assert.That(palette.Visible, Is.False);
        });
        await RunTicks(5);
        await Client.WaitAssertion(() =>
        {
            var cfg = Client.ResolveDependency<IConfigurationManager>();
            var scale = cfg.GetCVar(CVars.DisplayUIScale);
            var auto = cfg.GetCVar(CVars.ResAutoScaleEnabled);
            var grid = window.FindControl<GridContainer>("Grid");
            Assert.That(window.SetSize, Is.EqualTo(new Vector2(670, 520)));
            var catalog = window.FindControl<ScrollContainer>("Catalog");
            var prototypes = Client.ResolveDependency<IPrototypeManager>().EnumeratePrototypes<DecalPrototype>().ToArray();
            Assert.That(grid.ChildCount, Is.EqualTo(prototypes.Length));
            Assert.That(grid.Children.All(c => c.GetChild(0) is TextureButton { TextureNormal: not null }));
            Assert.That(window.FindControl<TextureRect>("Preview").Texture, Is.Not.Null);
            catalog.VScroll = 300;
            Assert.That(catalog.VScroll, Is.Positive);
            var longest = prototypes.MaxBy(p => p.ID.Length)!.ID;
            var label = window.FindControl<Label>("DecalName");
            label.Text = longest;
            try
            {
                cfg.SetCVar(CVars.ResAutoScaleEnabled, false);
                foreach (var factor in new[] { 1f, 1.25f, 1.5f })
                {
                    cfg.SetCVar(CVars.DisplayUIScale, factor);
                    Assert.That(window.UIScale, Is.EqualTo(factor));
                    var normal = new Vector2(670, 520);
                    var small = Vector2.Min(normal, new Vector2(1024, 600) / factor);
                    foreach (var size in new[] { normal, new Vector2(985, 740), small })
                    {
                        window.SetSize = size;
                        window.Measure(size);
                        window.Arrange(UIBox2.FromDimensions(Vector2.Zero, size));
                        TestContext.Out.WriteLine($"x{factor} {window.Size} catalog {catalog.Size} grid {grid.Size} columns {grid.Columns} count {grid.ChildCount}");
                        Assert.That(window.Width, Is.LessThanOrEqualTo(size.X + 1));
                        Assert.That(window.Height, Is.LessThanOrEqualTo(size.Y + 1));
                        Assert.That(catalog.Height, Is.GreaterThanOrEqualTo(128));
                        Assert.That(grid.Width, Is.LessThanOrEqualTo(catalog.Width));
                        var turn = window.FindControl<Button>("TurnPlus");
                        Assert.That(turn.GlobalPosition.X + turn.Width, Is.LessThanOrEqualTo(catalog.GlobalPosition.X + catalog.Width + 1));
                        Assert.That(grid.Columns, Is.EqualTo(size.X > 900 ? 14 : 7));
                        Assert.That(grid.GetChild(grid.Columns - 1).Position.Y, Is.EqualTo(grid.GetChild(0).Position.Y));
                        Assert.That(grid.GetChild(grid.Columns).Position.Y, Is.GreaterThan(grid.GetChild(0).Position.Y));
                        Assert.That(label.GlobalPosition.X + label.Width, Is.LessThanOrEqualTo(catalog.GlobalPosition.X + catalog.Width + 1));
                        Assert.That(window.FindControl<SpinBox>("Depth").GlobalPosition.Y + window.FindControl<SpinBox>("Depth").Height,
                            Is.LessThanOrEqualTo(window.GlobalPosition.Y + window.Height));
                        var favorites = window.FindControl<PanelContainer>("FavoritesBar");
                        var tabs = window.FindControl<Button>("DecalsTab");
                        Assert.That(tabs.GlobalPosition.Y - favorites.GlobalPosition.Y - favorites.Height, Is.InRange(0f, 7f));
                        var strip = window.FindControl<BoxContainer>("Swatches");
                        var field = window.FindControl<LineEdit>("FavoriteSearch");
                        Assert.That(field.GlobalPosition.X, Is.GreaterThanOrEqualTo(strip.GlobalPosition.X + strip.Width));
                        Assert.That(field.GlobalPosition.X + field.Width, Is.LessThanOrEqualTo(window.GlobalPosition.X + window.Width));
                        Assert.That(strip.GetChild(7).Width, Is.GreaterThanOrEqualTo(31));
                        Assert.That(window.FindControl<CheckBox>("EnableAuto").Visible);
                        Assert.That(grid.Height, Is.GreaterThan(catalog.Height));
                        Assert.That(grid.GetChild(0).GetChild(0).Width, Is.GreaterThanOrEqualTo(31));
                        Assert.That(window.FindControl<Button>("Eyedropper").GlobalPosition.X,
                            Is.GreaterThanOrEqualTo(catalog.GlobalPosition.X + catalog.Width - 1));
                    }
                }
            }
            finally
            {
                cfg.SetCVar(CVars.ResAutoScaleEnabled, auto);
                cfg.SetCVar(CVars.DisplayUIScale, scale);
            }

            var placement = CEntMan.System<DecalPlacementSystem>();
            using var editor = new DecalPlacerWindow();
            editor.Populate(prototypes);
            Assert.That(editor.FindControl<GridContainer>("Grid").ChildCount, Is.EqualTo(prototypes.Count(p => p.ShowMenu)));
            editor.Open();
            placement.UpdateDecalInfo("star", Color.Gold, 90, false, 1, false);
            Assert.That(placement.GetActiveDecal().Color, Is.EqualTo(Color.Gold));
            editor.Close();
            Assert.That(placement.GetActiveDecal().Color, Is.EqualTo(window.FindControl<ColorSelectorSliders>("DecalColor").Color));
            window.Close();
            Assert.That(placement.GetActiveDecal().Decal, Is.Null);
            CheckCompactPainter();
        });
    }

    private void CheckCompactPainter()
    {
        var size = new Vector2(640, 350);
        using var parent = new LayoutContainer { SetSize = size };
        UiMan.WindowRoot.AddChild(parent);
        try
        {
            void Layout()
            {
                parent.Measure(size);
                parent.Arrange(UIBox2.FromDimensions(Vector2.Zero, size));
            }

            Layout();
            using var window = new SprayPainterWindow();
            parent.AddChild(window);
            var messages = 0;
            window.OnDecalSettings = (_, _) => messages++;
            var saved = new SprayPainterComponent
            {
                Mode = SprayPainterMode.Decals,
                DecalId = "BitrunMapDecalEffectDecalCleanableBloodStateFloor1",
                DecalColor = Color.Gold,
            };
            window.Populate(new(), saved);
            Layout();
            Assert.That(window.Size, Is.EqualTo(size));
            Assert.That(window.Position, Is.EqualTo(Vector2.Zero));
            Assert.That(window.FindControl<Label>("DecalName").ToolTip, Is.EqualTo(saved.DecalId));
            Assert.That(window.FindControl<Label>("DecalName").Text!.Length, Is.LessThan(24));
            var scroll = window.FindControl<ScrollContainer>("WindowScroll");
            var depth = window.FindControl<SpinBox>("Depth");
            var picker = window.FindControl<Button>("Eyedropper");
            scroll.SetScrollValue(new Vector2(1000));
            // Scrolling only invalidates the viewport, not its already arranged parent.
            scroll.Arrange(UIBox2.FromDimensions(scroll.Position, scroll.Size));
            Assert.That(scroll.HScroll, Is.Positive);
            Assert.That(scroll.VScroll, Is.Positive);
            Assert.That(picker.GlobalPosition.X + picker.Width, Is.LessThanOrEqualTo(scroll.GlobalPosition.X + scroll.Width + 1));
            Assert.That(depth.GlobalPosition.Y + depth.Height, Is.LessThanOrEqualTo(scroll.GlobalPosition.Y + scroll.Height + 1));

            var search = window.FindControl<LineEdit>("Search");
            search.SetText("Warn", true);
            var rotation = window.FindControl<BoxContainer>("RotationRow").Children.OfType<FloatSpinBox>().Single();
            var angleText = rotation.Children.OfType<LineEdit>().Single();
            angleText.GrabKeyboardFocus();
            angleText.Text = "12.";
            saved.DecalId = "WarnEnd";
            saved.DecalColor = Color.Red;
            saved.DecalSnap = false;
            saved.DecalRotation = 90;
            saved.DecalZIndex = 5;
            window.Populate(new(), saved);
            window.Populate(new(), saved);
            Assert.That(window.FindControl<Label>("DecalName").Text, Is.EqualTo(saved.DecalId));
            Assert.That(window.FindControl<ColorSelectorSliders>("DecalColor").Color, Is.EqualTo(Color.Red));
            Assert.That(window.FindControl<CheckBox>("EnableSnap").Pressed, Is.False);
            Assert.That(rotation.Value, Is.EqualTo(90));
            Assert.That(depth.Value, Is.EqualTo(5));
            Assert.That(search.Text, Is.EqualTo("Warn"));
            Assert.That(angleText.Text, Is.EqualTo("12."));
            Assert.That(messages, Is.Zero);

            depth.Value = 6;
            depth.Value = 7;
            saved.DecalZIndex = 6;
            window.Populate(new(), saved);
            Assert.That(depth.Value, Is.EqualTo(7));
            saved.DecalZIndex = 7;
            window.Populate(new(), saved);
            Assert.That(messages, Is.EqualTo(2));

            // The first acknowledgement of 8 cannot also acknowledge the second 8.
            foreach (var value in new[] { 8, 9, 8, 10 })
                depth.Value = value;
            foreach (var value in new[] { 8, 9, 8, 10 })
            {
                saved.DecalZIndex = value;
                window.Populate(new(), saved);
                Assert.That(depth.Value, Is.EqualTo(10));
            }
            saved.DecalZIndex = 9;
            window.Populate(new(), saved);
            Assert.That(depth.Value, Is.EqualTo(9));
            Assert.That(messages, Is.EqualTo(6));
            window.Close();
        }
        finally
        {
            UiMan.WindowRoot.RemoveChild(parent);
        }
    }
}
