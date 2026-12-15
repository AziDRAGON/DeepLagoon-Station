using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Content.Client._DeepLagoon.WebUI;
using NUnit.Framework;
using Content.Shared._DeepLagoon.WebUI;
using Robust.Shared.Configuration;
using Robust.Shared.IoC;

namespace Content.Tests.Client;

public sealed partial class WebViewLifetimeTest
{
    private static TguiPanel ReadyPanel()
    {
        var config = IoCManager.Resolve<IConfigurationManager>();
        if (!config.IsCVarRegistered(WebUiCVars.DevServer.Name))
            config.RegisterCVar(WebUiCVars.DevServer.Name, "");
        var panel = new TguiPanel(forceTgui: true);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(GameWebView).GetField("_ready", flags)!.SetValue(panel.Web, true);
        typeof(TguiPanel).GetField("_styleInitialized", flags)!.SetValue(panel, true);
        return panel;
    }

    [Test]
    public void IncrementalReplayUsesLastPublishedFieldsEvenWhenTheBuilderIsReused()
    {
        var panel = ReadyPanel();
        var sent = new System.Collections.Generic.List<string>();
        panel.Web.Sending += (_, payload) => sent.Add(payload);
        var state = new TguiData().Number("count", 1).Bool("old\"", true);
        panel.SetIncrementalState("Demo", state);
        panel.SetIncrementalState("Demo", state);
        Assert.That(sent, Has.Count.EqualTo(1));
        panel.SetIncrementalState("Demo", state.Number("count", 2));
        Assert.That(sent[^1], Is.EqualTo("{\"data\":{\"count\":2},\"removedData\":[]}"));
        var latest = new TguiData().Number("count", 2);
        panel.SetIncrementalState("Demo", latest);
        Assert.That(sent[^1], Is.EqualTo("{\"data\":{},\"removedData\":[\"old\\\"\"]}"));
        latest.Number("count", 99);
        typeof(TguiPanel).GetMethod("Publish", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, null);
        using var replay = System.Text.Json.JsonDocument.Parse(sent[^1]);
        var data = replay.RootElement.GetProperty("data");
        Assert.That(data.GetProperty("count").GetInt32(), Is.EqualTo(2));
        Assert.That(data.TryGetProperty("old\"", out _), Is.False);
        panel.SetStaticData("{\"names\":[1]}");
        panel.SetIncrementalState("Demo", latest);
        Assert.That(sent[^1], Does.Contain("\"static_data\":{\"names\":[1]}"));
        panel.SetState("Demo", "{\"count\":0}");
        panel.SetIncrementalState("Demo", latest);
        Assert.That(sent[^1], Does.Contain("\"replaceData\":true").And.Contain("\"count\":99"));
    }

    // Use the real panel and message builder. There is deliberately no CEF instance or GPU work.
    [Test, Explicit("Run separately to compare per-update time and managed allocation on the same host.")]
    public void MeasureTguiPanelUpdates()
    {
        const int iterations = 100;
        var panel = ReadyPanel();
        var sends = 0;
        var length = 0;
        panel.Web.Sending += (_, payload) => { sends++; length = payload.Length; };
        var catalogue = new TguiData().Array("rows", Enumerable.Range(0, 1000).Select(i =>
            new TguiData().Number("id", i).String("name", "Товар " + i)
                .String("description", "Описание предмета номер " + i).Number("price", 50 + i).Bool("available", true)));
        var fields = new System.Collections.Generic.HashSet<string> { "rows" };
        TguiData State(int i) => catalogue.SelectFields(fields).Number("count", i);
        panel.SetIncrementalState("DeepLagoonDemo", State(-1));
        TestContext.Out.WriteLine($"snapshot={length} chars");
        foreach (var scenario in new[] { "unchanged", "delta", "replace" })
        {
            void Update(int i)
            {
                if (scenario == "replace") panel.SetState("DeepLagoonDemo", State(i).ToString());
                else panel.SetIncrementalState("DeepLagoonDemo", State(scenario == "unchanged" ? 0 : i));
            }
            var times = new double[11];
            var bytes = new long[times.Length];
            for (var sample = -3; sample < times.Length; sample++)
            {
                sends = 0;
                var start = GC.GetAllocatedBytesForCurrentThread();
                var time = Stopwatch.GetTimestamp();
                for (var i = 0; i < iterations; i++) Update(i);
                var us = Stopwatch.GetElapsedTime(time).TotalMicroseconds / iterations;
                var allocated = (GC.GetAllocatedBytesForCurrentThread() - start) / iterations;
                if (sample < 0) continue;
                Assert.That(sends, Is.EqualTo(scenario == "unchanged" ? 0 : iterations));
                times[sample] = us;
                bytes[sample] = allocated;
            }
            Array.Sort(times);
            Array.Sort(bytes);
            TestContext.Out.WriteLine($"{scenario} us/op={times[5]:F3} bytes/op={bytes[5]} sent={sends} chars={(sends == 0 ? 0 : length)}");
        }
    }
}
