using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Opc.AwsSettings.Tests.Unit;

namespace Opc.AwsSettings.Tests.EndToEnd;

/// <summary>
///     AWS Emulator (https://github.com/aws/aws-emulator) in Docker for the end-to-end tests, built from
///     tests/emulator/Dockerfile, published on a free port on 127.0.0.1 only, with telemetry off. Its per-run
///     <c>config</c>, <c>emulator_credentials</c> and <c>ca.pem</c> land in ~/.aws/emulator/{port}.
///     <para>
///         The container is shared by test runs and never stopped by them: configuration built with ReloadAfter keeps
///         polling until the test process exits (those providers cannot be disposed), and a failed poll crashes the
///         process. Later runs reuse it, which also keeps them fast; it exits by itself after 30 idle minutes, and is
///         replaced when the Dockerfile changes or E2E_REBUILD=1 rebuilds the image with the latest emulator release.
///     </para>
/// </summary>
internal sealed class EmulatorContainer
{
    private const string Image = "opc-awssettings-aws-emulator";
    private const string Name = "opc-awssettings-emulator";
    private const string PortLabel = "opc-awssettings.port";
    private const string ImageLabel = "opc-awssettings.image";

    /// <summary>Marks the ~/.aws/emulator/{port} folders this class created, so stale ones can be removed safely</summary>
    private const string MarkerFile = ".opc-awssettings";

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

    private EmulatorContainer(int port, string directory, X509Certificate2 certificateAuthority)
    {
        Endpoint = $"https://127.0.0.1:{port}";
        Directory = directory;
        CertificateAuthority = certificateAuthority;
    }

    public string Endpoint { get; }

    /// <summary>Holds this run's config, emulator_credentials and ca.pem</summary>
    public string Directory { get; }

    public X509Certificate2 CertificateAuthority { get; }

    private static string EmulatorRoot { get; } = Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".aws", "emulator");

    public static async Task<bool> IsDockerAvailableAsync()
    {
        try
        {
            return (await RunAsync(["info", "--format", "{{.ServerVersion}}"], throwOnError: false)).ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false; // docker CLI not installed
        }
    }

    /// <summary>Reuses the running emulator when it runs the current image, otherwise starts a new one</summary>
    public static async Task<EmulatorContainer> GetOrStartAsync()
    {
        var rebuild = System.Environment.GetEnvironmentVariable("E2E_REBUILD") == "1";
        var dockerfileDirectory = FindDockerfileDirectory();

        // Identifies what the container runs. Not the image id: build attestations change it on every build
        var imageId = Convert.ToHexString(
            SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(dockerfileDirectory, "Dockerfile"))))[..16];

        var running = await RunAsync(
            ["inspect", "-f", $"{{{{index .Config.Labels \"{ImageLabel}\"}}}} {{{{.State.Running}}}} {{{{index .Config.Labels \"{PortLabel}\"}}}}", Name],
            throwOnError: false);
        var state = running.Output.Trim().Split(' ');
        if (!rebuild && running.ExitCode == 0 && state is [var runningImage, "true", var label] && runningImage == imageId &&
            int.TryParse(label, out var runningPort))
        {
            var directory = DirectoryFor(runningPort);
            try
            {
                return new EmulatorContainer(runningPort, directory, await WaitUntilHealthyAsync(runningPort, directory));
            }
            catch (TimeoutException)
            {
                // Unhealthy or exiting on idle; replace it below
            }
        }

        return await StartAsync(imageId, dockerfileDirectory, rebuild);
    }

    private static async Task<EmulatorContainer> StartAsync(string imageId, string dockerfileDirectory, bool rebuild)
    {
        await RunAsync(["build", "-q", .. rebuild ? ["--pull", "--no-cache"] : Array.Empty<string>(), "-t", Image,
            dockerfileDirectory]);
        await RunAsync(["rm", "-f", Name], throwOnError: false);
        RemoveStaleDirectories();

        var port = TestNetwork.FreeLoopbackPort();
        var directory = DirectoryFor(port);
        System.IO.Directory.CreateDirectory(directory); // before docker run, otherwise Docker creates it owned by root
        await File.WriteAllTextAsync(Path.Combine(directory, MarkerFile), string.Empty);

        string[] user = OperatingSystem.IsLinux() ? ["--user", $"{getuid()}:{getgid()}"] : [];
        await RunAsync([
            "run", "-d", "--rm", "--name", Name, "--label", $"{PortLabel}={port}", "--label", $"{ImageLabel}={imageId}", .. user,
            "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--read-only",
            "-e", "EMULATOR_TELEMETRY=off",
            "-p", $"127.0.0.1:{port}:{port}",
            "-v", $"{directory}:/home/emulator/.aws/emulator/{port}",
            Image, "-p", port.ToString(), "--idle-timeout", "1800"
        ]);

        try
        {
            return new EmulatorContainer(port, directory, await WaitUntilHealthyAsync(port, directory));
        }
        catch (TimeoutException)
        {
            var logs = await RunAsync(["logs", Name], throwOnError: false);
            await RunAsync(["rm", "-f", Name], throwOnError: false);
            throw new InvalidOperationException($"AWS Emulator did not become healthy:\n{logs.Output}");
        }
    }

    /// <summary>
    ///     docker from PATH, or from where Docker Desktop and Homebrew install it: IDEs started from the macOS Dock or
    ///     Finder may not have those folders on PATH
    /// </summary>
    private static string DockerCli { get; } = new[]
        {
            "/usr/local/bin/docker", "/opt/homebrew/bin/docker",
            Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".docker", "bin", "docker"),
            "/Applications/Docker.app/Contents/Resources/bin/docker"
        }
        .Prepend(FindOnPath("docker"))
        .FirstOrDefault(File.Exists) ?? "docker";

    /// <summary>PATH plus docker's own folders, where its credential helpers (docker-credential-desktop) live</summary>
    private static string DockerPath { get; } = string.Join(Path.PathSeparator,
        new[]
            {
                Path.GetDirectoryName(DockerCli),
                Path.GetDirectoryName(File.Exists(DockerCli) ? new FileInfo(DockerCli).ResolveLinkTarget(true)?.FullName : null),
                System.Environment.GetEnvironmentVariable("PATH")
            }
            .Where(part => !string.IsNullOrEmpty(part)));

    private static string? FindOnPath(string name) =>
        (System.Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(directory => Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name))
        .FirstOrDefault(File.Exists);

    private static string DirectoryFor(int port) => Path.Combine(EmulatorRoot, port.ToString());

    /// <summary>Folders of earlier containers, which are gone by now; only ones this class created</summary>
    private static void RemoveStaleDirectories()
    {
        if (!System.IO.Directory.Exists(EmulatorRoot)) return;

        foreach (var directory in System.IO.Directory.EnumerateDirectories(EmulatorRoot))
        {
            if (!File.Exists(Path.Combine(directory, MarkerFile))) continue;
            try
            {
                System.IO.Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // Best effort
            }
        }
    }

    private static async Task<X509Certificate2> WaitUntilHealthyAsync(int port, string directory)
    {
        var caFile = Path.Combine(directory, "ca.pem");
        var deadline = DateTime.UtcNow + StartTimeout;

        while (!File.Exists(caFile))
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException();
            await Task.Delay(250);
        }

        var certificateAuthority = X509CertificateLoader.LoadCertificateFromFile(caFile);
        using var client = new HttpClient(EmulatorHttpClientFactory.CreateHandler(certificateAuthority));
        while (true)
        {
            try
            {
                using var response = await client.GetAsync($"https://127.0.0.1:{port}/__admin/health");
                if (response.StatusCode == HttpStatusCode.OK) return certificateAuthority;
            }
            catch (HttpRequestException)
            {
                // Still starting
            }

            if (DateTime.UtcNow > deadline)
            {
                certificateAuthority.Dispose();
                throw new TimeoutException();
            }

            await Task.Delay(250);
        }
    }

    private static string FindDockerfileDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "emulator");
            if (File.Exists(Path.Combine(candidate, "Dockerfile"))) return candidate;
        }

        throw new DirectoryNotFoundException("tests/emulator/Dockerfile not found above " + AppContext.BaseDirectory);
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(string[] arguments, bool throwOnError = true)
    {
        var startInfo = new ProcessStartInfo(DockerCli)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        startInfo.Environment["PATH"] = DockerPath;

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await stdout + await stderr;

        if (throwOnError && process.ExitCode != 0)
            throw new InvalidOperationException(
                $"docker {string.Join(' ', arguments)} failed with exit code {process.ExitCode}:\n{output}");

        return (process.ExitCode, output);
    }

    [DllImport("libc")]
    private static extern uint getuid();

    [DllImport("libc")]
    private static extern uint getgid();
}
