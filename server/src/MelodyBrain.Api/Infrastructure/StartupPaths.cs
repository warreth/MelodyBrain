using System.Runtime.InteropServices;

namespace MelodyBrain.Api.Infrastructure;

/// <summary>
/// Checks the writable state folders before the DI container or any native
/// model library is created. A failed startup should print a useful path and
/// exit with code 1, not surface as a SQLite error or a native cleanup crash.
/// </summary>
public static class StartupPaths
{
    public static string? EnsureWritable(string databasePath, string modelsRoot)
    {
        var databaseDirectory = Path.GetDirectoryName(databasePath);
        if (string.IsNullOrWhiteSpace(databaseDirectory))
        {
            return Describe("The database path has no parent directory.", databasePath);
        }

        foreach (var directory in new[] { databaseDirectory, modelsRoot })
        {
            if (!TryPrepare(directory, out var error))
            {
                return error;
            }
        }

        return null;
    }

    private static bool TryPrepare(string directory, out string? error)
    {
        error = null;
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".melodybrain-write-{Guid.NewGuid():N}");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or NotSupportedException
                                          or ArgumentException)
        {
            error = Describe(exception.Message, directory);
            return false;
        }
    }

    private static string Describe(string reason, string path)
    {
        var identity = OperatingSystem.IsLinux()
            ? $"UID:GID {GetEffectiveUid()}:{GetEffectiveGid()}"
            : $"user {Environment.UserName}";
        return $"""
            MelodyBrain cannot write its startup folders.
            Path: {path}
            Process: {identity}
            Reason: {reason}
            Fix the host folder ownership, or set PUID and PGID to the owner of the mounted folders.
            """;
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUid();

    [DllImport("libc", EntryPoint = "getegid")]
    private static extern uint GetEffectiveGid();
}
