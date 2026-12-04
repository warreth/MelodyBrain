namespace MelodyBrain.Api.Engine;

public static class PathHelpers
{
    public static string ResolveBundlePath(string configuredPath, string contentRoot)
    {
        var path = ResolvePath(configuredPath, contentRoot);
        if (File.Exists(Path.Combine(path, "brain.sqlite")))
        {
            return path;
        }

        var nested = Path.Combine(path, "bundle");
        if (File.Exists(Path.Combine(nested, "brain.sqlite")))
        {
            return nested;
        }

        throw new DirectoryNotFoundException(
            $"MelodyBrain bundle not found at '{path}' (expected brain.sqlite or bundle/brain.sqlite).");
    }

    public static string ResolvePath(string configuredPath, string contentRoot)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            throw new ArgumentException("A model path is required.", nameof(configuredPath));
        }

        if (Path.IsPathRooted(configuredPath))
        {
            return Path.GetFullPath(configuredPath);
        }

        var combined = Path.GetFullPath(Path.Combine(contentRoot, configuredPath));
        if (Directory.Exists(combined) || File.Exists(combined))
        {
            return combined;
        }

        // dotnet test / dotnet run sometimes use bin/Debug as the content root.
        var current = new DirectoryInfo(contentRoot);
        for (var i = 0; i < 8 && current is not null; i++, current = current.Parent)
        {
            var candidate = Path.GetFullPath(Path.Combine(current.FullName, configuredPath));
            if (Directory.Exists(candidate) || File.Exists(candidate))
            {
                return candidate;
            }
        }

        return combined;
    }

    public static string ResolveUrlOrPath(string value, string baseDirectory)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeFile))
        {
            return uri.Scheme == Uri.UriSchemeFile ? uri.LocalPath : uri.ToString();
        }

        return Path.GetFullPath(Path.Combine(baseDirectory, value));
    }

    public static string CombineUrl(string baseUrl, string relativeOrAbsolute)
    {
        if (Uri.TryCreate(relativeOrAbsolute, UriKind.Absolute, out var absolute))
        {
            return absolute.Scheme == Uri.UriSchemeFile ? absolute.LocalPath : absolute.ToString();
        }

        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)
            && (baseUri.Scheme == Uri.UriSchemeHttp || baseUri.Scheme == Uri.UriSchemeHttps))
        {
            return new Uri(baseUri, relativeOrAbsolute).ToString();
        }

        var baseDirectory = File.Exists(baseUrl)
            ? Path.GetDirectoryName(Path.GetFullPath(baseUrl)) ?? Directory.GetCurrentDirectory()
            : baseUrl;
        return Path.GetFullPath(Path.Combine(baseDirectory, relativeOrAbsolute));
    }
}
