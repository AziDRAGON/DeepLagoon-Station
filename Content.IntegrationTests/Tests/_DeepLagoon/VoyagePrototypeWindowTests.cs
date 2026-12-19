using Content.Shared._DeepLagoon.Voyages;
using Content.Client.Cargo.UI;
using Robust.Shared.GameObjects;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Content.Client._DeepLagoon.Economy;
using Content.Client._DeepLagoon.Voyages;
using Content.Shared._FarHorizons.StarSystem.Prototypes;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.ResourceManagement;
using Robust.Shared.Input;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class VoyagePrototypeWindowTests
{
    [Test]
    public async Task SuccessfulSnapshotClearsTemporaryReadinessStatus()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            using var window = new VoyagePrototypeWindow();
            var result = (Label)typeof(VoyagePrototypeWindow).GetField("_result",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
            foreach (var status in new[] { "Система рейсов ещё не готова", "Загрузка системы рейсов. Повторите запрос через несколько секунд" })
            {
                window.Apply(new VoyageSnapshot { Status = status });
                Assert.That(result.Text, Is.EqualTo(status));
                window.Apply(new VoyageSnapshot { Origin = "Колосс-Централ" });
                Assert.That(result.Visible, Is.False);
                Assert.That(result.Text, Is.Empty);
            }
            window.Apply(new VoyageSnapshot { Origin = "Колосс-Централ", Status = "Груз принят" });
            window.Apply(new VoyageSnapshot { Origin = "Колосс-Централ" });
            Assert.That(result.Text, Is.EqualTo("Груз принят"), "Polling preserves actual operation results.");
        });
        await pair.CleanReturnAsync();
    }

    private static VoyageContactWindow Agree(VoyagePrototypeWindow window, Control root, VoyageOrderView order)
    {
        var requests = new List<VoyageRequest>();
        window.Request += requests.Add;
        Press(Descendants(window).OfType<Button>().Single(b => b.Text == "Открыть сеанс связи"));
        var contact = Descendants(root).OfType<VoyageContactWindow>().Single();
        var message = order.Description.Length > 0 ? order.Description : "Условия поставки.";
        window.ApplyContactResponse(new VoyageContactResponse { Order = order, Operation = requests.Last().Operation,
            Message = message, Chance = .5 });
        contact.RevealMessage();
        Assert.That(Descendants(contact).OfType<RichTextLabel>().Single(l => l.Name == "VoyageContactMessage").GetMessage(), Is.EqualTo(message));
        Press(Descendants(contact).OfType<Button>().Single(b => b.Name == "VoyageContactAccept"));
        Assert.That(requests.Last().Reply, Is.EqualTo(VoyageReply.Accept));
        window.ApplyContactResponse(new VoyageContactResponse { Order = order, Operation = requests.Last().Operation,
            Message = "Условия согласованы.", Chance = .5, Accepted = true });
        contact.RevealMessage();
        window.Request -= requests.Add;
        return contact;
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (var child in root.Children) { yield return child; foreach (var nested in Descendants(child)) yield return nested; }
    }
    private static void Press(Button button) => ((Action<BaseButton.ButtonEventArgs>)typeof(BaseButton)
        .GetField("OnPressed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
        .GetValue(button)!).Invoke(null!);
    private static void Pick(OptionButton picker, int id) => ((Action<OptionButton.ItemSelectedEventArgs>)typeof(OptionButton)
        .GetField("OnItemSelected", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
        .GetValue(picker)!).Invoke(new OptionButton.ItemSelectedEventArgs(id, picker));

    [Test]
    public async Task ContactPrintsTextAndASingleClickRevealsItWithoutChoosingAnAnswer()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        VoyagePrototypeWindow window = null!;
        VoyageContactWindow contact = null!;
        Control speech = null!;
        var requests = new List<VoyageRequest>();
        var message = string.Concat(Enumerable.Repeat("Ожидаем поставку медицинских материалов. ", 8));
        var order = new VoyageOrderView("contact-test", "helios", "Заказ", "Brutepack", 3, 4500, "Госпиталь", "Бинты ×3",
            message, "Поставка", "Медицинская помощь", "Медицина", new("Иван Тестов", "human/male/short-calm-0", "test"));
        await pair.Client.WaitAssertion(() =>
        {
            window = new VoyagePrototypeWindow(new NetEntity(123));
            window.Request += requests.Add;
            window.OpenCentered();
            window.Apply(new VoyageSnapshot { Origin = "Колосс", Orders = [order], Known = ["helios"] });
            window.SelectSystem("helios");
            Press(Descendants(window).OfType<Button>().Single(b => b.Text == "Открыть сеанс связи"));
            var root = pair.Client.ResolveDependency<IUserInterfaceManager>().WindowRoot;
            contact = Descendants(root).OfType<VoyageContactWindow>().Single();
            window.ApplyContactResponse(new VoyageContactResponse { Order = order, Operation = requests.Last().Operation,
                Message = message, Emotion = "irritated", Chance = .5 });
            Assert.That(contact.IsTyping, Is.True);
            Assert.That(Descendants(contact).OfType<Button>().Single(b => b.Name == "VoyageContactAccept").Disabled, Is.True);
            speech = Descendants(contact).Single(c => c.Name == "VoyageContactSpeech");
        });
        await pair.Client.WaitRunTicks(8);
        await pair.Client.WaitAssertion(() =>
        {
            var text = Descendants(contact).OfType<RichTextLabel>().Single(l => l.Name == "VoyageContactMessage").GetMessage();
            Assert.That(text.Length, Is.InRange(1, message.Length - 1));
        });
        var point = new ScreenCoordinates(speech.GlobalPixelPosition + speech.PixelSize / 2, speech.Window!.Id);
        await pair.Client.DoGuiEvent(speech, new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Down, point, false, Vector2.Zero, Vector2.Zero));
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(contact.IsTyping, Is.False);
            Assert.That(Descendants(contact).OfType<RichTextLabel>().Single(l => l.Name == "VoyageContactMessage").GetMessage(), Is.EqualTo(message));
            Assert.That(requests, Has.Count.EqualTo(1), "Skipping cannot also accept the offer.");
            Assert.That(Descendants(contact).OfType<Button>().Single(b => b.Name == "VoyageContactAccept").Disabled, Is.False);
            window.ApplyContactResponse(new VoyageContactResponse { Order = order, Operation = requests.Last().Operation,
                Message = message, Emotion = "irritated", Chance = .5 });
            Assert.That(contact.IsTyping, Is.False, "A duplicate network response cannot restart the message or its sound.");
        });
        await pair.Client.WaitRunTicks(60);
        await pair.Client.WaitAssertion(() =>
        {
            var portrait = Descendants(contact).OfType<VoyagePortraitControl>().Single(p => p.Name == "VoyageContactPortrait");
            Assert.That(portrait.Emotion, Is.EqualTo("irritated"), "Skipping restores the response expression without loading a prebuilt portrait.");
            Press(Descendants(contact).OfType<Button>().Single(b => b.Name == "VoyageContactAccept"));
            Assert.That(requests.Last().Action, Is.EqualTo(VoyageAction.ReplyContact));
            Assert.That(requests.Last().Reply, Is.EqualTo(VoyageReply.Accept));
            window.ApplyContactResponse(new VoyageContactResponse { Order = order, Operation = requests.Last().Operation,
                Message = message, Accepted = true, Chance = .5 });
            Assert.That(contact.IsTyping, Is.True);
            contact.Close();
            Assert.That(contact.IsTyping, Is.False);
            window.Close(); window.Dispose();
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task NativePrototypeUsesRealAssetsAndClickingASystemOpensItsOrdersAtBothWindowSizes()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true, PreloadClientResources = true });
        VoyagePrototypeWindow window = null!;
        CargoBountyMenu console = null!;
        await pair.Client.WaitAssertion(() =>
        {
            var prototypes = pair.Client.ResolveDependency<IPrototypeManager>();
            var resources = pair.Client.ResolveDependency<IResourceCache>();
            var catalog = pair.Client.EntMan.System<VoyagePortraitCacheSystem>().Catalog;
            Assert.That(catalog.Groups.Length, Is.GreaterThanOrEqualTo(8));
            foreach (var group in catalog.Groups)
                Assert.That(catalog.Variants(group, "base"), Is.Not.Empty);
            var cargo = new CargoBountyMenu(); cargo.OpenCentered();
            Assert.That(Descendants(cargo).OfType<Button>().Any(b => b.Text == "Карта рейсов"), Is.True);
            cargo.Close(); cargo.Dispose();
            window = new VoyagePrototypeWindow(); window.OpenCentered();
            foreach (var system in window.Model.Systems)
            {
                Assert.That(prototypes.HasIndex<PlanetTypePrototype>(system.PlanetType), Is.True);
                foreach (var order in system.Orders) Assert.That(prototypes.HasIndex<EntityPrototype>(order.Prototype), Is.True, order.Prototype);
            }
            foreach (var size in new[] { new Vector2(920, 640), new Vector2(1240, 790) })
            {
                var width = size.X; window.SetSize = size;
                window.Measure(size); window.Arrange(UIBox2.FromDimensions(Vector2.Zero, size));
                Assert.That(window.Map.Width, Is.GreaterThan(width * .52));
                var sidebar = Descendants(window).Single(c => c.Name == "VoyageSidebarPanel");
                Assert.That(sidebar.Width, Is.EqualTo(360).Within(1));
                Assert.That(sidebar.GlobalPosition.X - (window.Map.GlobalPosition.X + window.Map.Width), Is.InRange(25, 27));
                Assert.That(sidebar.GlobalPosition.X + sidebar.Width, Is.GreaterThan(window.GlobalPosition.X + window.Width - 25));
                Assert.That(window.Map.GlobalPosition.X + window.Map.Width, Is.LessThanOrEqualTo(window.GlobalPosition.X + window.Width));
                var ordersScroll = Descendants(window).Single(c => c.Name == "VoyageOrdersScroll");
                Assert.That(ordersScroll.Height, Is.GreaterThan(sidebar.Height * .65f), "Orders use the sidebar height at the minimum window size.");
                foreach (var label in Descendants(window).OfType<Label>().Where(c => c.VisibleInTree && c.Size.X > 0))
                    Assert.That(label.GlobalPosition.X + label.Width, Is.LessThanOrEqualTo(window.GlobalPosition.X + window.Width + 1));
            }
            Assert.That(Descendants(window).OfType<TradeItemPreview>().Any(p => p.LayerCount > 0), Is.True);
        });
        await pair.Client.WaitRunTicks(2);
        var expandedWidth = 0f;
        await pair.Client.WaitAssertion(() =>
        {
            expandedWidth = window.Map.Width;
            Press(Descendants(window).OfType<Button>().Single(c => c.Name == "VoyageSidebarToggle"));
        });
        await pair.Client.WaitRunTicks(2);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(Descendants(window).Single(c => c.Name == "VoyageSidebarPanel").Visible, Is.False);
            Assert.That(window.Map.Width, Is.GreaterThan(expandedWidth));
            Press(Descendants(window).OfType<Button>().Single(c => c.Name == "VoyageSidebarToggle"));
        });
        await pair.Client.WaitRunTicks(2);
        async Task Click(Button button)
        {
            var point = new ScreenCoordinates(button.GlobalPixelPosition + button.PixelSize / 2, button.Window!.Id);
            foreach (var state in new[] { BoundKeyState.Down, BoundKeyState.Up })
                await pair.Client.DoGuiEvent(button, new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, state, point, false, Vector2.Zero, Vector2.Zero));
        }
        Button hireTab = null!, hire = null!;
        await pair.Client.WaitAssertion(() => hireTab = Descendants(window).OfType<Button>().Single(b => b.Name == "VoyageSection-2"));
        await Click(hireTab);
        await pair.Client.WaitAssertion(() => hire = Descendants(window).OfType<Button>().Single(b => b.Text?.StartsWith("Нанять · 6") == true));
        await Click(hire);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(window.Model.Crews.Count, Is.EqualTo(1));
            Assert.That(window.Model.HiringBudget, Is.EqualTo(144000));
            var badge = Descendants(window.Map).Single(c => c.Name == "Demand-colossus");
            var center = window.Map.ScreenPosition(window.Model.System(VoyagePrototype.Home).Position) / window.Map.UIScale;
            var label = Descendants(window.Map).Single(c => c.Name == "SystemLabel-colossus");
            Assert.That(badge.GlobalPosition.Y, Is.GreaterThanOrEqualTo(label.GlobalPosition.Y + label.Height + 7));
            Assert.That(badge.Height, Is.EqualTo(40).Within(1));
            Assert.That(Descendants(badge).OfType<TradeItemPreview>().All(p => p.Width >= 36 && p.Height >= 36), Is.True);
        });
        var map = window.Map;
        var pixel = map.ScreenPosition(window.Model.System("nereid").Position);
        var screen = new ScreenCoordinates(map.GlobalPixelPosition + pixel, map.Window!.Id);
        await pair.Client.DoGuiEvent(map, new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Down, screen,
            false, pixel / map.UIScale, pixel));
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(map.Selected, Is.EqualTo("nereid"));
            Assert.That(Descendants(window).OfType<Label>().Any(label => label.Text == "Нереида"), Is.True);
            Assert.That(Descendants(window).OfType<Button>().Count(button => button.Text == "Открыть сеанс связи"), Is.EqualTo(2));
            window.SelectSystem("echo");
            Assert.That(Descendants(window).OfType<Button>().Any(button => button.Text == "Подготовить разведку" && !button.Disabled), Is.True);
            Assert.That(Descendants(window).OfType<Button>().Any(button => button.Text == "Выбрать заказ"), Is.False);
        });
        Button dispatch = null!;
        await pair.Client.WaitAssertion(() =>
        {
            Press(Descendants(window).OfType<Button>().Single(b => b.Text == "Подготовить разведку"));
            var root = pair.Client.ResolveDependency<IUserInterfaceManager>().WindowRoot;
            Pick(Descendants(root).OfType<OptionButton>().Single(b => b.Name == "VoyageFlightCrewPicker"), 1);
            Press(Descendants(root).OfType<Button>().Single(b => b.Text == "Далее: отправка"));
            dispatch = Descendants(root).OfType<Button>().Single(b => b.Text == "Отправить разведку");
        });
        await pair.Client.WaitRunTicks(2);
        await Click(dispatch);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(window.Model.IsBusy(window.Model.Crews.Single()), Is.True);
            window.Close(); window.Dispose();
            console = new CargoBountyMenu(); console.OnVoyageMapPressed += () => pair.Client.ResolveDependency<IEntityManager>().System<VoyagePrototypeUiSystem>().Open(); console.OpenCentered();
            hireTab = Descendants(console).OfType<Button>().Single(b => b.Text == "Карта рейсов");
        });
        await Click(hireTab);
        await pair.Client.WaitAssertion(() =>
        {
            var ui = pair.Client.ResolveDependency<IEntityManager>().System<VoyagePrototypeUiSystem>();
            Assert.That(ui.Window?.IsOpen, Is.True);
            ui.Window!.Model.Hire("cargo"); ui.Window.Close(); ui.Open();
            Assert.That(ui.Window.Model.Crews.Count, Is.EqualTo(1));
            ui.Window.Close(); console.Close(); console.Dispose();
            var live = new VoyagePrototypeWindow(new NetEntity(123));
            var snapshot = new VoyageSnapshot { Origin = "Колосс", Bank = 50000, Clock = 100,
                Orders = [new("real-order", "helios", "Заказ", "FoodBurgerPlain", 3, 4500, "Колосс", "Бургеры ×3",
                    "Полное описание поставки.", "Краткое описание поставки.", "Припасы для столовой", "Еда и напитки", new("Марта Соколова", "human/female/short-calm-0"))],
                Crews = [new(Guid.NewGuid(), "cargo", 1)] };
            live.Apply(snapshot); live.SelectSystem("helios");
            Assert.That(Descendants(live).OfType<RichTextLabel>().Any(l => l.GetMessage() == "Краткое описание поставки."), Is.True);
            Assert.That(Descendants(live).OfType<Label>().Any(l => l.Text == "Припасы для столовой"), Is.True);
            Assert.That(Descendants(live).OfType<RichTextLabel>().Single(l => l.Name == "VoyageCustomerName").GetMessage(), Is.EqualTo("Марта Соколова"));
            Assert.That(Descendants(live).OfType<RichTextLabel>().Single(l => l.Name == "VoyageCustomerOrganization").GetMessage(), Is.EqualTo("Колосс"));
            var contact = Agree(live, pair.Client.ResolveDependency<IUserInterfaceManager>().WindowRoot, snapshot.Orders[0]);
            var card = Descendants(contact).OfType<Button>().Single(b => b.Text == "В корзину доставки");
            snapshot.Clock += 2; live.Apply(snapshot);
            Assert.That(Descendants(contact).OfType<Button>().Single(b => b.Text == "В корзину доставки"), Is.SameAs(card), "A clock-only refresh must not interrupt a click by replacing the button.");
            live.Dispose();
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task SingleOrderUsesChosenCrewAndOnlyDispatchesAfterConfirmation()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            var requests = new List<VoyageRequest>();
            using var window = new VoyagePrototypeWindow(new NetEntity(123));
            window.Request += requests.Add;
            window.OpenCentered();
            var root = pair.Client.ResolveDependency<IUserInterfaceManager>().WindowRoot;
            var crewA = Guid.NewGuid(); var crewB = Guid.NewGuid();
            var snapshot = new VoyageSnapshot
            {
                Origin = "Колосс", Bank = 50000, Known = ["helios", "nereid"],
                Orders = [new("manual-order", "helios", "Заказ", "FoodBurgerPlain", 3, 4500, "Колосс", "Бургеры ×3")],
                Crews = [new(crewA, "cargo", 1), new(crewB, "express", 2)]
            };
            window.Apply(snapshot); window.SelectSystem("helios");
            Assert.That(Descendants(window).OfType<OptionButton>().Any(b => b.Name == "VoyageFlightCrewPicker"), Is.False);
            Button Find(string text) => Descendants(root).OfType<Button>().Single(b => b.Text == text);
            Agree(window, root, snapshot.Orders[0]);
            requests.Clear();
            Press(Find("Подготовить рейс"));
            var picker = Descendants(root).OfType<OptionButton>().Single(b => b.Name == "VoyageFlightCrewPicker");
            Assert.That(Find("Далее: отправка").Disabled, Is.True);
            Pick(picker, 2);
            Press(Find("Далее: отправка"));
            Assert.That(Find("Отправить рейс").Disabled, Is.False);
            Press(Find("Назад: выбор экипажа"));
            Assert.That(Find("Далее: отправка").Disabled, Is.False, "Back preserves the selected crew.");
            Assert.That(requests, Is.Empty, "Reading the order and selecting a crew must not launch or spend anything.");
            window.SelectSystem("nereid");
            Press(Find("Далее: отправка")); Press(Find("Отправить рейс")); Press(Find("Отправить рейс"));
            Assert.That(requests, Has.Count.EqualTo(1), "Repeated confirmation must not submit another operation.");
            Assert.That(requests[0].Action, Is.EqualTo(VoyageAction.Dispatch));
            Assert.That(requests[0].Destination, Is.EqualTo("helios"), "The prepared destination is independent of the map selection.");
            Assert.That(requests[0].Order, Is.EqualTo("manual-order"));
            Assert.That(requests[0].Crew, Is.EqualTo(crewB));

            snapshot.Status = "Груз недоступен"; window.Apply(snapshot);
            snapshot.Status = "";
            snapshot.Flights = [new(Guid.NewGuid(), true, crewB, "Занят", ["colossus", "helios"], 0, 60, 120, false, false, false, "Колосс")];
            window.Apply(snapshot);
            Assert.That(Find("Отправить рейс").Disabled, Is.True);
            Press(Find("Отправить рейс"));
            Assert.That(requests, Has.Count.EqualTo(1), "A crew that became busy cannot be dispatched from stale confirmation.");
            window.Close();
            Assert.That(Descendants(root).OfType<OptionButton>().Any(b => b.Name == "VoyageFlightCrewPicker"), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task SeparateCartsOnlyConfirmTheMatchingQuoteAndClearTheCommittedBasket()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            var requests = new List<VoyageRequest>();
            using var window = new VoyagePrototypeWindow(new NetEntity(123));
            window.Request += requests.Add;
            window.OpenCentered();
            var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
            var snapshot = new VoyageSnapshot { Origin = "Колосс", Bank = 50000,
                Known = ["helios", "nereid"],
                Orders = [new("food", "helios", "Бургеры", "FoodBurgerPlain", 3, 4500, "Колосс", "Бургеры ×3")],
                Products = [new("steel", "SheetSteel", "Сталь", 150)] };
            window.Apply(snapshot); window.SelectSystem("helios");
            void Press(Button button) => ((Action<BaseButton.ButtonEventArgs>)typeof(BaseButton)
                .GetField("OnPressed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(button)!).Invoke(null!);
            Button Find(string text) => Descendants(window).OfType<Button>().Single(b => b.Text == text);
            var contact = Agree(window, ui.WindowRoot, snapshot.Orders[0]);
            Press(Descendants(contact).OfType<Button>().Single(b => b.Text == "В корзину доставки"));
            Press(Find("В корзину закупок"));
            window.SelectSystem("nereid"); Press(Find("В корзину закупок"));
            var calculate = Descendants(window).OfType<Button>().Where(b => b.Text == "Рассчитать корзину").ToArray();
            requests.Clear(); Press(calculate[0]);
            Assert.That(requests.Single().Action, Is.EqualTo(VoyageAction.QuoteImportCart));
            Assert.That(requests[0].Cart.Select(l => l.Sector), Is.EquivalentTo(new[] { "helios", "nereid" }));
            Assert.That(requests[0].Cart.All(l => l.Product == "steel" && l.Order == ""), Is.True);
            var operation = requests[0].Operation;
            VoyageCartQuoteView Quote(Guid id) => new(id, true, 2, 6000, 300, 0, 8000, 1700,
                [new("helios", "Гелиос", "Сталь", "Транспорт", 1, 60, .1, 300, 0, 8000)]);
            snapshot.CartQuote = Quote(Guid.NewGuid()); window.Apply(snapshot);
            Assert.That(Descendants(ui.WindowRoot).OfType<Button>().Any(b => b.Text == "Нанять экипажи и отправить корзину"), Is.False);
            snapshot.CartQuote = Quote(operation); window.Apply(snapshot);
            var confirm = Descendants(ui.WindowRoot).OfType<Button>().Single(b => b.Text == "Нанять экипажи и отправить корзину");
            Assert.That(requests, Has.Count.EqualTo(1), "Receiving a quote must not spend money.");
            Press(confirm);
            Assert.That(requests.Last().Action, Is.EqualTo(VoyageAction.ConfirmCart));
            Assert.That(requests.Last().Quote, Is.EqualTo(operation));
            snapshot.CartCommitted = operation; window.Apply(snapshot);
            requests.Clear(); Press(calculate[0]);
            Assert.That(requests, Is.Empty, "Only the committed import basket is cleared.");
            Press(calculate[1]);
            Assert.That(requests.Single().Action, Is.EqualTo(VoyageAction.QuoteDeliveryCart));
            Assert.That(requests[0].Cart.Single().Order, Is.EqualTo("food"));
            window.Close();
        });
        await pair.CleanReturnAsync();
    }
}
