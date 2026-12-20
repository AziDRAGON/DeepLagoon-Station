using System;
using System.Linq;
using Content.Server.Power.Pow3r;
using Robust.Shared.Threading;
using static Content.Server.Power.Pow3r.PowerState;

namespace Content.IntegrationTests.Tests.Power;

[TestFixture]
public sealed class PowerSolverSchedulingTests
{
    [TestCase(72, 10)]
    [TestCase(128, 10)]
    [TestCase(72, 64)]
    public async Task AutomaticSchedulingMatchesSerialSolver(int networksPerLayer, int loadsPerNetwork)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var server = pair.Server;
        await server.WaitAssertion(() =>
        {
            var parallel = server.ResolveDependency<IParallelManager>();
            var automatic = new BatteryRampPegSolver();
            var serial = new BatteryRampPegSolver(disableParallel: true);
            var actualState = CreateState(networksPerLayer, loadsPerNetwork);
            var expectedState = CreateState(networksPerLayer, loadsPerNetwork);

            for (var tick = 0; tick < 8; tick++)
            {
                if (tick == 3)
                {
                    ReconnectFirstBattery(actualState);
                    ReconnectFirstBattery(expectedState);
                }

                automatic.Tick(0.5f, actualState, parallel);
                serial.Tick(0.5f, expectedState, parallel);
                Assert.That(Snapshot(actualState), Is.EqualTo(Snapshot(expectedState)), $"Power state differs at tick {tick}");
            }
        });
        await pair.CleanReturnAsync();
    }

    private static PowerState CreateState(int networksPerLayer, int loadsPerNetwork)
    {
        var state = new PowerState();
        for (var i = 0; i < networksPerLayer; i++)
        {
            var upstream = new Network();
            state.Networks.Allocate(out upstream.Id) = upstream;
            var downstream = new Network();
            state.Networks.Allocate(out downstream.Id) = downstream;

            var source = new Supply { MaxSupply = 450f + i };
            state.Supplies.Allocate(out source.Id) = source;
            upstream.Supplies.Add(source.Id);

            for (var loadIndex = 0; loadIndex < loadsPerNetwork; loadIndex++)
            {
                var load = new Load { DesiredPower = 30f + loadIndex, Enabled = loadIndex % 7 != 0 };
                state.Loads.Allocate(out load.Id) = load;
                downstream.Loads.Add(load.Id);
            }

            var battery = new Battery
            {
                Capacity = 30000f,
                CurrentStorage = 9000f,
                MaxChargeRate = 350f,
                MaxSupply = 650f,
                Efficiency = 0.9f,
                LinkedNetworkCharging = upstream.Id,
                LinkedNetworkDischarging = downstream.Id,
            };
            state.Batteries.Allocate(out battery.Id) = battery;
            upstream.BatteryLoads.Add(battery.Id);
            downstream.BatterySupplies.Add(battery.Id);
        }

        return state;
    }

    private static void ReconnectFirstBattery(PowerState state)
    {
        var battery = state.Batteries.Values.First();
        var newNetwork = state.Networks.Values.Last();
        state.Networks[battery.LinkedNetworkDischarging].BatterySupplies.Remove(battery.Id);
        newNetwork.BatterySupplies.Add(battery.Id);
        battery.LinkedNetworkDischarging = newNetwork.Id;
        state.GroupedNets = null;
    }

    private static int[] Snapshot(PowerState state) => state.Networks.Values
        .SelectMany(network => new[] { network.LastCombinedLoad, network.LastCombinedSupply, network.LastCombinedMaxSupply })
        .Concat(state.Loads.Values.Select(load => load.ReceivingPower))
        .Concat(state.Supplies.Values.SelectMany(supply => new[]
        {
            supply.CurrentSupply, supply.SupplyRampTarget, supply.SupplyRampPosition,
        }))
        .Concat(state.Batteries.Values.SelectMany(battery => new[]
        {
            battery.CurrentReceiving, battery.CurrentStorage, battery.LoadingNetworkDemand, battery.CurrentSupply,
            battery.SupplyRampTarget, battery.SupplyRampPosition,
        }))
        .Select(BitConverter.SingleToInt32Bits)
        .ToArray();
}
