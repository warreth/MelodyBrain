using System.Diagnostics;
using MelodyBrain.Api.Configuration;

namespace MelodyBrain.Api.Tests;

public sealed class DockerStartupTests
{
    private static string RepoRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null
                   && !File.Exists(Path.Combine(directory.FullName, "server", "docker-entrypoint.sh")))
            {
                directory = directory.Parent;
            }
            return directory?.FullName
                   ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
        }
    }

    [Fact]
    public void EntrypointIsExecutableShellSyntax()
    {
        var entrypoint = Path.Combine(RepoRoot, "server", "docker-entrypoint.sh");
        Assert.True(File.Exists(entrypoint));
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(entrypoint);
            Assert.True(mode.HasFlag(UnixFileMode.UserExecute),
                "docker-entrypoint.sh must be executable in git and in the image.");
        }

        var text = File.ReadAllText(entrypoint);
        Assert.Contains("PUID", text, StringComparison.Ordinal);
        Assert.Contains("PGID", text, StringComparison.Ordinal);
        Assert.Contains("gosu", text, StringComparison.Ordinal);
        Assert.Contains("chown -R", text, StringComparison.Ordinal);
        Assert.Contains("exec dotnet", text, StringComparison.Ordinal);

        if (!OperatingSystem.IsWindows())
        {
            var result = Run("/bin/sh", ["-n", entrypoint]);
            Assert.Equal(0, result.ExitCode);
        }
    }

    [Fact]
    public void EntrypointNonRootBranchStartsTheApiWithoutChown()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"mb-entry-{Guid.NewGuid():N}");
        var data = Path.Combine(root, "data");
        var models = Path.Combine(root, "models");
        var bin = Path.Combine(root, "bin");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(models);
        Directory.CreateDirectory(bin);
        try
        {
            var fakeDotnet = Path.Combine(bin, "dotnet");
            File.WriteAllText(fakeDotnet, "#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$MB_TEST_ARGS\"\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(fakeDotnet,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var argsFile = Path.Combine(root, "args.txt");
            var environment = new Dictionary<string, string>
            {
                ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                ["MB_TEST_ARGS"] = argsFile,
                ["MELODYBRAIN_DATA_DIR"] = data,
                ["MELODYBRAIN_MODELS_DIR"] = models,
                ["MELODYBRAIN_APP_DLL"] = "MelodyBrain.Api.dll",
            };
            var result = Run("/bin/sh",
                [Path.Combine(RepoRoot, "server", "docker-entrypoint.sh"), "--urls", "http://127.0.0.1:8080"],
                environment);

            Assert.Equal(0, result.ExitCode);
            var arguments = File.ReadAllLines(argsFile);
            Assert.Equal(["MelodyBrain.Api.dll", "--urls", "http://127.0.0.1:8080"], arguments);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void EntrypointRootBranchDropsPrivilegesThroughGosu()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"mb-entry-root-{Guid.NewGuid():N}");
        var data = Path.Combine(root, "data");
        var models = Path.Combine(root, "models");
        var bin = Path.Combine(root, "bin");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(models);
        Directory.CreateDirectory(bin);
        try
        {
            WriteScript(Path.Combine(bin, "id"), "#!/bin/sh\nif [ \"$1\" = \"-u\" ]; then echo 0; else /usr/bin/id \"$@\"; fi\n");
            // A non-root test process cannot really chown. Fake the owner
            // check and the chown call so the full root branch runs, then
            // assert the entrypoint asked for both folders to be handed to
            // PUID:PGID before it execs gosu.
            WriteScript(Path.Combine(bin, "stat"),
                "#!/bin/sh\nif [ \"$1\" = \"-c\" ] && [ \"$2\" = \"%u:%g\" ]; then echo 1001:1001; "
                + "else exec /usr/bin/stat \"$@\"; fi\n");
            WriteScript(Path.Combine(bin, "chown"),
                "#!/bin/sh\nprintf '%s\\n' \"$@\" >> \"$MB_TEST_CHOWN\"\n");
            WriteScript(Path.Combine(bin, "gosu"), "#!/bin/sh\nshift\nexec \"$@\"\n");
            WriteScript(Path.Combine(bin, "dotnet"), "#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$MB_TEST_ARGS\"\n");

            var argsFile = Path.Combine(root, "args.txt");
            var chownFile = Path.Combine(root, "chown.txt");
            var environment = new Dictionary<string, string>
            {
                ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                ["MB_TEST_ARGS"] = argsFile,
                ["MB_TEST_CHOWN"] = chownFile,
                ["PUID"] = "1000",
                ["PGID"] = "1000",
                ["MELODYBRAIN_DATA_DIR"] = data,
                ["MELODYBRAIN_MODELS_DIR"] = models,
                ["MELODYBRAIN_APP_DLL"] = "MelodyBrain.Api.dll",
            };
            var result = Run("/bin/sh",
                [Path.Combine(RepoRoot, "server", "docker-entrypoint.sh"), "--urls", "http://127.0.0.1:8080"],
                environment);

            Assert.Equal(0, result.ExitCode);
            var arguments = File.ReadAllLines(argsFile);
            Assert.Equal(["MelodyBrain.Api.dll", "--urls", "http://127.0.0.1:8080"], arguments);
            var chowns = File.ReadAllText(chownFile);
            Assert.Contains("1000:1000", chowns, StringComparison.Ordinal);
            Assert.Contains(data, chowns, StringComparison.Ordinal);
            Assert.Contains(models, chowns, StringComparison.Ordinal);
            Assert.True(Directory.Exists(data));
            Assert.True(Directory.Exists(models));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    private static void WriteScript(string path, string content)
    {
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void AppConfigStore_CreatesMissingSubdirectories()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-config-{Guid.NewGuid():N}");
        try
        {
            var database = Path.Combine(root, "nested", "state", "app_config.sqlite");
            var store = new AppConfigStore(database);
            Assert.Equal(database, store.DatabasePath);
            Assert.True(File.Exists(database));
            store.SaveSettings(new AppSettings { ModelTier = "lite" });
            Assert.Equal("lite", store.GetSettings().ModelTier);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void AppConfigStore_UnwritableDirectoryNamesThePath()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"mb-config-ro-{Guid.NewGuid():N}");
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(data);
        try
        {
            File.SetUnixFileMode(data,
                UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var database = Path.Combine(data, "app_config.sqlite");
            var error = Assert.Throws<AppConfigUnavailableException>(
                () => new AppConfigStore(database));
            Assert.Contains(database, error.Message, StringComparison.Ordinal);
            Assert.Contains(data, error.Message, StringComparison.Ordinal);
            Assert.Contains("not writable", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try
            {
                File.SetUnixFileMode(data,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch { /* best effort */ }
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void ComposeFilesUseOneModelRootAndTheEntrypointCapabilities()
    {
        var rootCompose = File.ReadAllText(Path.Combine(RepoRoot, "docker-compose.yml"));
        var siteCompose = File.ReadAllText(Path.Combine(RepoRoot, "site", "compose.yml"));
        Assert.Equal(rootCompose, siteCompose);

        foreach (var file in new[]
                 {
                     "docker-compose.yml",
                     "site/compose.yml",
                     "site/compose-beta.yml",
                     "site/compose-stack.yml",
                     "site/compose-stack-beta.yml",
                 })
        {
            var text = File.ReadAllText(Path.Combine(RepoRoot, file));
            Assert.DoesNotContain("/app/model\n", text, StringComparison.Ordinal);
            Assert.Contains("/app/models", text, StringComparison.Ordinal);
            Assert.Contains("PUID", text, StringComparison.Ordinal);
            Assert.Contains("PGID", text, StringComparison.Ordinal);
            Assert.Contains("CHOWN", text, StringComparison.Ordinal);
            Assert.Contains("SETUID", text, StringComparison.Ordinal);
            Assert.Contains("SETGID", text, StringComparison.Ordinal);
            Assert.Contains("DAC_OVERRIDE", text, StringComparison.Ordinal);
        }

        var production = File.ReadAllText(
            Path.Combine(RepoRoot, "server", "src", "MelodyBrain.Api", "appsettings.Production.json"));
        Assert.Contains("/app/models", production, StringComparison.Ordinal);
        Assert.DoesNotContain("/app/model\"", production, StringComparison.Ordinal);
    }

    private static (int ExitCode, string Output) Run(
        string file,
        string[] arguments,
        Dictionary<string, string>? environment = null)
    {
        var info = new ProcessStartInfo(file)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        if (environment is not null)
        {
            foreach (var (key, value) in environment) info.Environment[key] = value;
        }
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }
}
