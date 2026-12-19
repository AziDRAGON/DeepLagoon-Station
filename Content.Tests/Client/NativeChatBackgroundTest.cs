using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Content.Client._DeepLagoon.WebUI;
using Moq;
using NUnit.Framework;
using Robust.Client.Graphics;
using Robust.Shared.ContentPack;
using Robust.UnitTesting;

namespace Content.Tests.Client;

[TestFixture]
public sealed class NativeChatBackgroundTest : RobustUnitTest
{
    public override UnitTestProject Project => UnitTestProject.Client;

    [TestCase("chat_background")]
    [TestCase("character_orbit")]
    [TestCase("character_clouds")]
    public void ShaderParserPreservesDecimalLiteralsInGeneratedFunctionBodies(string shader)
    {
        var path = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory,
            $"../../Resources/Textures/_DeepLagoon/Shaders/{shader}.swsl"));
        var parser = typeof(ShaderPrototype).Assembly.GetType("Robust.Client.Graphics.ShaderParser", true)!;
        var parse = parser.GetMethod("Parse", new[] { typeof(string), typeof(IResourceManager) })!;
        var source = File.ReadAllText(path);
        if (shader is "character_orbit" or "character_clouds")
        {
            // Sprite effects can replace a cached auxiliary sampler between frames.
            Assert.That(source, Does.Not.Contain("sampler2D"));
            Assert.That(source, Does.Contain("zTexture("));
        }
        var parsed = parse.Invoke(null,
            new object[] { source, new Mock<IResourceManager>().Object })!;
        var functions = (IEnumerable) parsed.GetType().GetProperty("Functions")!.GetValue(parsed)!;
        foreach (var function in functions)
        {
            var body = (string) function.GetType().GetProperty("Body")!.GetValue(function)!;
            // SWSL accepts .09 but emits separate tokens ". 09", which GLSL
            // rejects. Check the translated bodies rather than parsing alone.
            Assert.That(Regex.IsMatch(body, @"\.\s+\d"), Is.False, body);
        }
    }

    [Test]
    public void CharacterOrbitClearsWhenMotionStopsOrPanelChanges()
    {
        using var background = new NativeChatBackground();
        var bounds = typeof(NativeChatBackground).GetField("_orbitBounds", BindingFlags.NonPublic | BindingFlags.Instance)!;
        const string config = """{"mode":0,"opacity":0.5,"reduced":0,"base":"#202020ff","background":"#151515ff","left":0,"top":0,"width":1,"height":1""";
        const string orbit = ""","orbit":{"left":0.25,"top":0.125,"width":0.25,"height":0.875}}""";
        background.Configure(config + orbit);
        Assert.That(bounds.GetValue(background), Is.EqualTo(new System.Numerics.Vector4(0.25f, 0.125f, 0.25f, 0.875f)));
        background.Configure(config.Replace("\"reduced\":0", "\"reduced\":1") + orbit);
        Assert.That(bounds.GetValue(background), Is.EqualTo(default(System.Numerics.Vector4)));
        background.Configure(config + orbit);
        background.Configure(config + "}");
        Assert.That(bounds.GetValue(background), Is.EqualTo(default(System.Numerics.Vector4)));
        background.Configure(config + orbit);
        background.Reset();
        Assert.That(bounds.GetValue(background), Is.EqualTo(default(System.Numerics.Vector4)));
    }

    [Test]
    public void ConfigurationSupportsAllPresetsAndRejectsInvalidInput()
    {
        using var background = new NativeChatBackground();
        var mode = typeof(NativeChatBackground).GetField("_mode", BindingFlags.NonPublic | BindingFlags.Instance)!;
        for (var i = 0; i <= 11; i++)
        {
            background.Configure("{\"mode\":" + i + ",\"opacity\":0.5,\"reduced\":0," +
                "\"base\":\"#202020ff\",\"background\":\"#151515ff\"," +
                "\"left\":0,\"top\":0.1,\"width\":1,\"height\":0.9}");
            Assert.That(mode.GetValue(background), Is.EqualTo(i));
        }
        background.Configure("{\"mode\":999}");
        Assert.That(mode.GetValue(background), Is.EqualTo(11));
        background.Reset();
        Assert.That(mode.GetValue(background), Is.Zero);
    }
}
