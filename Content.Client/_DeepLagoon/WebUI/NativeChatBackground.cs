using System.Numerics;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Shared.Prototypes;

namespace Content.Client._DeepLagoon.WebUI;

/// <summary>Native chat and character backgrounds below the CEF texture.</summary>
public sealed class NativeChatBackground : Control
{
    private ShaderInstance? _shader;
    private int _mode;
    private float _opacity;
    private bool _reduced;
    private Color _base;
    private Color _background;
    private Vector4 _bounds;
    private bool _shaderSettingsDirty = true;
    private Vector2 _shaderOrigin;
    private Vector2 _shaderSize;
    private float _shaderScale;
    private static readonly ProtoId<ShaderPrototype> OrbitShaderId = "DeepLagoonCharacterOrbit";
    private static readonly ProtoId<ShaderPrototype> CloudShaderId = "DeepLagoonCharacterClouds";
    private Vector4 _orbitBounds;
    private ShaderInstance? _orbitShader, _cloudShader;
    private Texture? _orbitTexture, _cloudTexture;

    public NativeChatBackground()
    {
        HorizontalExpand = VerticalExpand = true;
        MouseFilter = MouseFilterMode.Ignore;
    }

    public void Reset()
    {
        _mode = 0;
        _orbitBounds = default;
    }

    public void Configure(string payload)
    {
        if (!TguiActionData.TryParse(payload, out var data) ||
            !data!.TryInt("mode", out var mode) || mode is < 0 or > 11 ||
            !data.TryFloat("opacity", out var opacity) ||
            !data.TryInt("reduced", out var reduced) ||
            !data.TryFloat("left", out var left) || !data.TryFloat("top", out var top) ||
            !data.TryFloat("width", out var width) || !data.TryFloat("height", out var height) ||
            data.String("base") is not { } baseHex || !Color.TryFromHex(baseHex, out var baseColor) ||
            data.String("background") is not { } backgroundHex || !Color.TryFromHex(backgroundHex, out var background)) return;
        _mode = mode;
        _opacity = Math.Clamp(opacity, 0, 1);
        _reduced = reduced != 0;
        _base = baseColor;
        _background = background;
        _bounds = new Vector4(Math.Clamp(left, 0, 1), Math.Clamp(top, 0, 1),
            Math.Clamp(width, 0, 1), Math.Clamp(height, 0, 1));
        _shaderSettingsDirty = true;
        _orbitBounds = default;
        if (!_reduced && data.Object("orbit") is { } orbit &&
            orbit.TryFloat("left", out var x) && orbit.TryFloat("top", out var y) &&
            orbit.TryFloat("width", out var w) && orbit.TryFloat("height", out var h) &&
            x is >= 0 and < 1 && y is >= 0 and < 1 && w > 0 && h > 0)
        {
            _orbitBounds = new Vector4(x, y, Math.Min(w, 1 - x), Math.Min(h, 1 - y));
        }
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        if (_mode != 0 && Size.X > 0 && Size.Y > 0)
            DrawChat(handle);

        if (_orbitBounds.Z <= 0 || PixelSize.X <= 0 || PixelSize.Y <= 0)
            return;

        // CEF sends viewport fractions. DrawingHandleScreen is already in physical
        // pixels, so neither the browser's zoom nor UIScale needs another multiplier.
        Vector2 pixels = PixelSize;
        var origin = new Vector2(_orbitBounds.X, _orbitBounds.Y) * pixels;
        var size = new Vector2(_orbitBounds.Z, _orbitBounds.W) * pixels;
        _orbitTexture ??= IoCManager.Resolve<IResourceCache>()
            .GetResource<TextureResource>("/Textures/_DeepLagoon/CharacterEditor/character-orbit.webp").Texture;
        _cloudTexture ??= IoCManager.Resolve<IResourceCache>()
            .GetResource<TextureResource>("/Textures/_DeepLagoon/CharacterEditor/orbit-clouds.png").Texture;
        _orbitShader ??= IoCManager.Resolve<IPrototypeManager>().Index(OrbitShaderId).InstanceUnique();
        _cloudShader ??= IoCManager.Resolve<IPrototypeManager>().Index(CloudShaderId).InstanceUnique();

        // Clyde rebinds the primary texture on every draw. Custom samplers share
        // texture units with clothing and tattoos even when uniforms are cached.
        handle.UseShader(_orbitShader);
        handle.DrawTextureRect(_orbitTexture, UIBox2.FromDimensions(origin, size));
        var lower = new Vector2(0, size.Y * .5f);
        handle.UseShader(_cloudShader);
        handle.DrawTextureRect(_cloudTexture, UIBox2.FromDimensions(origin + lower, size - lower));
        handle.UseShader(null);
    }

    private void DrawChat(DrawingHandleScreen handle)
    {
        // Backing color preserves the theme of the transparent ancestor surfaces.
        handle.DrawRect(UIBox2.FromDimensions(Vector2.Zero, Size), _base);
        var origin = new Vector2(_bounds.X * Width, _bounds.Y * Height);
        var size = Vector2.Min(new Vector2(_bounds.Z * Width, _bounds.W * Height), Size - origin);
        if (size.X <= 0 || size.Y <= 0) return;
        _shader ??= IoCManager.Resolve<IPrototypeManager>().Index<ShaderPrototype>("DeepLagoonChatBackground").InstanceUnique();
        if (_shaderSettingsDirty)
        {
            _shader.SetParameter("mode", _mode);
            _shader.SetParameter("intensity", _opacity);
            _shader.SetParameter("reduced", _reduced ? 1f : 0f);
            _shader.SetParameter("background", _background);
            _shaderSettingsDirty = false;
        }
        var screenOrigin = (GlobalPosition + origin) * UIScale;
        if (_shaderOrigin != screenOrigin || _shaderSize != size || _shaderScale != UIScale)
        {
            _shader.SetParameter("origin", screenOrigin);
            _shader.SetParameter("size", size);
            _shader.SetParameter("ui_scale", UIScale);
            _shaderOrigin = screenOrigin;
            _shaderSize = size;
            _shaderScale = UIScale;
        }
        handle.UseShader(_shader);
        handle.DrawRect(UIBox2.FromDimensions(origin, size), Color.White);
        handle.UseShader(null);
    }

    [Obsolete("Controls should only be removed from UI tree instead of being disposed")]
    protected override void Dispose(bool disposing)
    {
        _cloudShader?.Dispose();
        _orbitShader?.Dispose();
        _shader?.Dispose();
        base.Dispose(disposing);
    }
}
