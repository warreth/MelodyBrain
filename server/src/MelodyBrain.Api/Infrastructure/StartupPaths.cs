using System.Runtime.InteropServices;
using MelodyBrain.Api.Hub;

namespace MelodyBrain.Api.Infrastructure;

/// <summary>
/// Checks the writable state folders before the DI container or any native
/// model library is created. A failed startup should print a useful path and
/// exit with code 1, not surface as a SQLite error or a native cleanup crash.
/// </summary>
public sealed record StartupPreflightPaths(string DatabasePath, string ModelsRoot);

public static class StartupPaths
{
    public const long LowDiskNoModelBytes = 1500L * 1024 * 1024;
    public const long LowDiskGeneralBytes = 500L * 1024 * 1024;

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

    /// <summary>
    /// Non-fatal startup checks surfaced in /api/v1/status and Overview.
    /// </summary>
    public static IReadOnlyList<HubDiagnosticWarningDto> RunSoftChecks(
        string databasePath,
        string modelsRoot,
        bool hasModel,
        Func<string, long?>? freeSpaceProvider = null)
    {
        var warnings = new List<HubDiagnosticWarningDto>();
        var getFreeBytes = freeSpaceProvider ?? GetAvailableFreeBytes;
        var dataDir = Path.GetDirectoryName(databasePath);

        if (!string.IsNullOrWhiteSpace(dataDir) && !TryProbeWritable(dataDir, out var dataErr))
        {
            warnings.Add(new HubDiagnosticWarningDto
            {
                Code = "data_dir_not_writable",
                Severity = "error",
                Message = $"MelodyBrain cannot write to {dataDir}. Fix folder permissions or set PUID and PGID to match the folder owner. ({dataErr})",
                Count = 1,
            });
        }

        if (!string.IsNullOrWhiteSpace(modelsRoot) && !TryProbeWritable(modelsRoot, out var modelErr))
        {
            warnings.Add(new HubDiagnosticWarningDto
            {
                Code = "models_dir_not_writable",
                Severity = "error",
                Message = $"MelodyBrain cannot write to {modelsRoot}. Fix folder permissions or set PUID and PGID to match the folder owner. ({modelErr})",
                Count = 1,
            });
        }

        var threshold = hasModel ? LowDiskGeneralBytes : LowDiskNoModelBytes;
        var freeBytes = getFreeBytes(modelsRoot);
        if (freeBytes is >= 0 && freeBytes < threshold)
        {
            var freeMb = freeBytes.Value / (1024 * 1024);
            var message = hasModel
                ? $"Low disk space on the models volume ({freeMb} MB free). Free space before installing model updates."
                : $"Low disk space on the models volume ({freeMb} MB free). Installing Lite 1M needs at least 1.5 GB free.";
            warnings.Add(new HubDiagnosticWarningDto
            {
                Code = "low_disk_space",
                Severity = "warning",
                Message = message,
                Count = 1,
            });
        }

        return warnings;
    }

    private static long? GetAvailableFreeBytes(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root)) return null;
            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryProbeWritable(string directory, out string? error)
    {
        error = null;
        try
        {
            if (File.Exists(directory))
            {
                error = "Path points to a file instead of a directory.";
                return false;
            }
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".melodybrain-check-{Guid.NewGuid():N}");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or NotSupportedException
                                   or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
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
