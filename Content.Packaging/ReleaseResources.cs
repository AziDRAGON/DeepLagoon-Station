using Robust.Packaging.AssetProcessing;
using Robust.Packaging.AssetProcessing.Passes;

namespace Content.Packaging;

internal static class ReleaseResources
{
    // The launcher enumerates the "Locale/en-US" prefix, which also matches the translation
    // work directory. Keep that directory out of both the client manifest and server resources.
    public static AssetPass DropDraftLocale(AssetPass input, AssetPass presets)
    {
        var filter = new AssetPassFilterDrop(file =>
            file.Path.StartsWith("Locale/en-US rewrite/", StringComparison.Ordinal))
        {
            Name = "DropDraftLocale",
        };
        filter.AddDependency(input).AddBefore(presets);
        return filter;
    }
}
