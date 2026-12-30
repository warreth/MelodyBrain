using Microsoft.AspNetCore.Http;

namespace MelodyBrain.JellyfinPlugin.Api;

internal static class JellyfinRequestHeaders
{
    public static string? ResolveClientName(HttpContext? context)
    {
        if (context?.Request is null)
        {
            return null;
        }
        var embyClient = context.Request.Headers["X-Emby-Client"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(embyClient))
        {
            return embyClient.Trim();
        }
        var auth = context.Request.Headers["X-Emby-Authorization"].FirstOrDefault()
                   ?? context.Request.Headers["Authorization"].FirstOrDefault();
        var fromAuth = ExtractQuotedAuthValue(auth, "Client=\"");
        if (!string.IsNullOrWhiteSpace(fromAuth))
        {
            return fromAuth;
        }
        var ua = context.Request.Headers["User-Agent"].FirstOrDefault();
        return string.IsNullOrWhiteSpace(ua) ? null : ua.Split(' ')[0].Trim();
    }

    public static string? ResolveDeviceId(HttpContext? context)
    {
        if (context?.Request is null)
        {
            return null;
        }
        var embyDevice = context.Request.Headers["X-Emby-Device-Id"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(embyDevice))
        {
            return embyDevice.Trim();
        }
        var auth = context.Request.Headers["X-Emby-Authorization"].FirstOrDefault()
                   ?? context.Request.Headers["Authorization"].FirstOrDefault();
        return ExtractQuotedAuthValue(auth, "DeviceId=\"");
    }

    private static string? ExtractQuotedAuthValue(string? authHeader, string prefix)
    {
        if (string.IsNullOrWhiteSpace(authHeader))
        {
            return null;
        }
        var idx = authHeader.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }
        var start = idx + prefix.Length;
        var end = authHeader.IndexOf('"', start);
        if (end <= start)
        {
            return null;
        }
        var value = authHeader[start..end].Trim();
        return value.Length > 0 ? value : null;
    }
}
