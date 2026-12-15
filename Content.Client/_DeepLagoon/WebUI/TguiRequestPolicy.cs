namespace Content.Client._DeepLagoon.WebUI;

/// <summary>A TGUI window owns one document. Assets and bridge requests are never navigations.</summary>
internal sealed class TguiRequestPolicy(bool chat, string? devOrigin)
{
    private const string Origin = "res://deeplagoon";
    private const string Root = "/Web/DeepLagoon/";
    private const string Bridge = Origin + Root + "bridge?";

    public string DocumentUrl { get; } = (devOrigin == null ? Origin + Root : devOrigin + "/") +
        (chat ? "chat.html" : "interface.html");

    public bool AllowsDocument(string url, string method, bool redirect) =>
        !redirect && method == "GET" && url == DocumentUrl;

    // Called on the CEF request thread. A non-null message is the only path into the UI queue.
    public bool AllowsRequest(string url, string method, bool navigation, bool download, string? initiator,
        out string? message)
    {
        message = null;
        if (download || method != "GET") return false;
        if (navigation) return url == DocumentUrl;
        if (url.StartsWith("data:", StringComparison.Ordinal)) return true;

        // Check the raw URL before parsing it. The signed WebView exposes GET but no request body.
        if (url.StartsWith(Bridge, StringComparison.Ordinal))
        {
            if (initiator != (devOrigin ?? Origin) || url.Length - Bridge.Length is < 3 or > 65535 ||
                url.Contains('#')) return false;
            var separator = url.IndexOf('&', Bridge.Length);
            if (separator <= Bridge.Length || separator == url.Length - 1) return false;
            message = url[Bridge.Length..];
            return true;
        }

        if (!WikiNavigationPolicy.TryUri(url, out var uri)) return false;
        if (TguiDevelopmentPolicy.IsResource(uri, devOrigin)) return true;
        return uri.Scheme == "res" && uri.Host == "deeplagoon" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            uri.AbsolutePath.StartsWith(Root, StringComparison.Ordinal) && WikiNavigationPolicy.IsPath(uri.AbsolutePath) &&
            uri.AbsolutePath != Root + "bridge";
    }
}
