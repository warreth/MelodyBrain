namespace MelodyBrain.Api.Connectors;

public static class UrlValidation
{
    public static bool TryNormalizeHttpUrl(
        string? value,
        out string normalized,
        out string error)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            error = "is required.";
            return false;
        }

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "must be an absolute http or https address.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "must not contain credentials.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            error = "must not contain a query string or fragment.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "must include a host.";
            return false;
        }

        normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        error = string.Empty;
        return true;
    }
}
