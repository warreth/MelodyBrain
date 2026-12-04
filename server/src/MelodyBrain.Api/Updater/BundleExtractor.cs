using SharpCompress.Readers;
using SharpCompress.Readers.Tar;
using ZstdSharp;

namespace MelodyBrain.Api.Updater;

public sealed class BundleExtractor
{
    public static readonly string[] RequiredFiles =
    [
        "brain.sqlite",
        "vectors.usearch",
        "artists.usearch",
        "bundle_meta.json",
    ];

    public async Task ExtractAsync(Stream tarZst, string targetDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tarZst);
        var fullTarget = Path.GetFullPath(targetDirectory);
        var parent = Path.GetDirectoryName(fullTarget)
                     ?? throw new InvalidOperationException("Target directory has no parent.");
        Directory.CreateDirectory(parent);

        var working = fullTarget + ".extracting";
        if (Directory.Exists(working))
        {
            Directory.Delete(working, recursive: true);
        }
        Directory.CreateDirectory(working);

        var tempTar = Path.Combine(Path.GetTempPath(), $"melodybrain-{Guid.NewGuid():N}.tar");
        try
        {
            await using (var decompressed = new DecompressionStream(tarZst))
            await using (var file = File.Create(tempTar))
            {
                await decompressed.CopyToAsync(file, cancellationToken);
            }

            var extracted = new HashSet<string>(StringComparer.Ordinal);
            using (var reader = TarReader.OpenReader(tempTar, ReaderOptions.ForFilePath))
            {
                while (reader.MoveToNextEntry())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (reader.Entry.IsDirectory)
                    {
                        continue;
                    }

                    var name = Path.GetFileName(reader.Entry.Key ?? string.Empty);
                    if (!RequiredFiles.Contains(name, StringComparer.Ordinal))
                    {
                        continue;
                    }
                    if (!extracted.Add(name))
                    {
                        throw new InvalidDataException($"Bundle contains duplicate entry '{name}'.");
                    }

                    await using var entry = reader.OpenEntryStream();
                    await using var destination = File.Create(Path.Combine(working, name));
                    await entry.CopyToAsync(destination, cancellationToken);
                }
            }

            var missing = RequiredFiles.Where(name => !extracted.Contains(name)).ToArray();
            if (missing.Length > 0)
            {
                throw new InvalidDataException($"Bundle is missing: {string.Join(", ", missing)}");
            }

            if (Directory.Exists(fullTarget))
            {
                Directory.Delete(fullTarget, recursive: true);
            }
            Directory.Move(working, fullTarget);
        }
        finally
        {
            if (File.Exists(tempTar))
            {
                File.Delete(tempTar);
            }
            if (Directory.Exists(working))
            {
                Directory.Delete(working, recursive: true);
            }
        }
    }
}
