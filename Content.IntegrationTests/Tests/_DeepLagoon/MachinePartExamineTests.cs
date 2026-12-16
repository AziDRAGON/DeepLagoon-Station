using Content.Server.Examine;
using Content.Shared.Construction.Components;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class MachinePartExamineTests
{
    [Test]
    public async Task ExamineDistinguishesStockPartTierFromUpgradeRating()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var observer = entities.SpawnEntity("MobHuman", map.GridCoords);
            var examine = entities.System<ExamineSystem>();

            void Check(string id, string type, int tier, int rating)
            {
                var part = entities.SpawnEntity(id, map.GridCoords);
                var text = examine.GetExamineText(part, observer).ToString();
                Assert.That(entities.GetComponent<MachinePartComponent>(part).Rating, Is.EqualTo(rating), id);
                Assert.That(text, Does.Contain($"Тир: {tier} (рейтинг: {rating})"), id);
                Assert.That(text, Does.Contain($"Тип: {type}"), id);
            }

            Check("QuadraticCapacitorStockPart", "Конденсатор", 4, 6);
            Check("BluespaceMatterBinStockPart", "Ёмкость материи", 4, 6);
            Check("FemtoManipulatorStockPart", "Манипулятор", 4, 6);
            Check("SuperCapacitorStockPart", "Конденсатор", 3, 4);
            Check("SuperMatterBinStockPart", "Ёмкость материи", 3, 4);
            Check("PicoManipulatorStockPart", "Манипулятор", 3, 4);
            Check("AdvancedCapacitorStockPart", "Конденсатор", 2, 3);
            Check("AdvancedMatterBinStockPart", "Ёмкость материи", 2, 3);
            Check("NanoManipulatorStockPart", "Манипулятор", 2, 3);
            Check("CapacitorStockPart", "Конденсатор", 1, 1);
            Check("MatterBinStockPart", "Ёмкость материи", 1, 1);
            Check("MicroManipulatorStockPart", "Манипулятор", 1, 1);
            Check("CapacitorEconomy1", "Конденсатор", 1, 1);
            Check("CapacitorEconomy2", "Конденсатор", 2, 3);
            Check("CapacitorEconomy3", "Конденсатор", 3, 4);

            var cell = entities.SpawnEntity("PowerCellMedium", map.GridCoords);
            var cellText = examine.GetExamineText(cell, observer).ToString();
            Assert.That(cellText, Does.Contain("Рейтинг: 2").And.Contain("Тип: Батарея").And.Not.Contain("Тир:"));
        });
        await pair.CleanReturnAsync();
    }
}
