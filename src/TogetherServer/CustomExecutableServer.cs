using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TogetherServer;

internal static class CustomExecutableServer
{
    internal const int MaximumPasswordLength = 128;

    public static GameValidation? Validate(ServerProfile profile)
    {
        if (profile.CustomExecutable is not { Template: not null } options)
            return new("TemplateRequired", "Choose a valid server template.");
        try
        {
            options.ValidateBinding(profile.GamePort);
            if (!IsLocalPath(profile.ExecutablePath) ||
                !Path.GetExtension(profile.ExecutablePath).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                IsScriptHost(profile.ExecutablePath))
                return new("TemplateExecutableInvalid", "Choose a locally installed dedicated server .exe. Use Custom scripts for script-based setups.");
            if (!IsLocalPath(profile.WorldDirectory) || !IsLocalPath(options.WorkingDirectory))
                return new("TemplateDirectoryInvalid", "Choose fully qualified local working and save directories.");
            _ = options.ExpandArguments(profile.GamePort, profile.WorldDirectory, profile.WorldId);
            return null;
        }
        catch (ArgumentException ex)
        {
            return new("InvalidServerTemplate", ex.Message);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException)
        {
            return new("TemplatePathInvalid", "One of the selected server paths could not be resolved.");
        }
    }

    public static GameValidation? ValidateLaunch(LocalData data, ServerProfile profile)
    {
        if (Validate(profile) is { } validation) return validation;
        var options = profile.CustomExecutable!;
        if (!OperatingSystem.IsWindows())
            return new("WindowsRequired", "Executable Custom servers require Windows.");
        if (!ManagedImportFiles.PlainFile(profile.ExecutablePath))
            return new("TemplateExecutableMissing", "Choose an existing dedicated server executable.");
        if (!Directory.Exists(options.WorkingDirectory) || !Directory.Exists(profile.WorldDirectory))
            return new("TemplateDirectoryMissing", "The selected working and save directories must both exist.");
        if (options.Template.CommandTransport == "Rcon" &&
            ReadPassword(data, profile.Id, profile.ExecutablePath, options) is null)
            return new("TemplateRconPasswordRequired", "Save the RCON password for this executable, working directory, and management port before starting.");
        return null;
    }

    public static IReadOnlyList<GamePort> Ports(int gamePort, CustomExecutableOptions options)
    {
        var ports = new List<GamePort> { new(options.Template.PrimaryProtocol, gamePort, "Game") };
        ports.AddRange(options.Template.AdditionalPorts);
        if (options.Template.CommandTransport == "Rcon" && options.EffectiveManagementPort is int managementPort)
            ports.Add(new("TCP", managementPort, "Local RCON", "IPv4"));
        return ports;
    }

    public static string? FileLogPath(CustomExecutableOptions? options) =>
        options is { Template: { LogSource: "File", LogFile: { } file } }
            ? Path.GetFullPath(file, options.WorkingDirectory) : null;

    public static string? CredentialFile(ServerProfile profile) =>
        profile.Kind == GameKinds.Custom && profile.CustomExecutable is { } options
            ? CredentialFile(profile.Id, profile.ExecutablePath, options) : null;

    private static string? CredentialFile(Guid profileId, string executablePath, CustomExecutableOptions options)
    {
        if (options.Template?.CommandTransport != "Rcon" || options.EffectiveManagementPort is not int port ||
            !IsLocalPath(executablePath) || !IsLocalPath(options.WorkingDirectory))
            return null;
        var executable = Path.GetFullPath(executablePath).ToUpperInvariant();
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.WorkingDirectory)).ToUpperInvariant();
        var binding = FormattableString.Invariant($"{executable}\n{directory}\n{port}");
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(binding)));
        return $"template-rcon-{profileId:N}-{digest}.protected";
    }

    public static bool ValidPassword(string? password) =>
        password is { Length: > 0 and <= MaximumPasswordLength } && CustomConsoleCommand.IsValid(password);

    private static string? ReadPassword(LocalData data, Guid profileId, string executable,
        CustomExecutableOptions options)
    {
        var file = CredentialFile(profileId, executable, options);
        var password = file is null ? null : data.LoadProtectedJson<string>(file);
        return ValidPassword(password) ? password : null;
    }

    public static GameHealthResult Health(ManagedRun run)
    {
        return run.CustomExecutable?.Template.StatusProtocol switch
        {
            "TcpListener" => TcpListenerHealth(run.GamePort),
            "A2S" => QueryHealth(ValveServerQuery.Info(run.GamePort).Players),
            "MinecraftJava" => QueryHealth(MinecraftStatusProbe.Java(run.GamePort)?.Players),
            "MinecraftBedrock" => QueryHealth(MinecraftStatusProbe.Bedrock(run.GamePort)?.Players),
            _ => new(true, "CustomProcessRunning", "Running",
                "The managed executable is running. Readiness and occupancy are unavailable.")
        };
    }

    private static GameHealthResult TcpListenerHealth(int port)
    {
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
            client.ConnectAsync(IPAddress.Loopback, port, timeout.Token).GetAwaiter().GetResult();
            return new(true, "CustomTcpOpen", "Listening",
                "The local TCP listener accepted a connection. Readiness and occupancy are unavailable.");
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
        {
            return new(false, "CustomTcpUnavailable", "Starting", "Waiting for the configured local TCP listener.");
        }
    }

    internal static GameHealthResult QueryHealth(GamePlayerCount? players) => players is null
        ? new(false, "CustomStatusUnavailable", "Starting", "Waiting for a valid reply to the configured game status query.")
        : new(true, "CustomStatusAnswered", "Listening",
            "The configured local game query answered. Player counts are display-only on this profile.",
            players.Online, players.Capacity);

    public static async Task<string?> SendAsync(LocalData data, Process process, ManagedRun run,
        string command, bool stopping, CancellationToken cancellationToken)
    {
        var options = run.CustomExecutable ?? throw new InvalidOperationException("Choose an executable Custom server.");
        if (options.Template.CommandTransport != "Rcon")
        {
            await WindowsConsoleProcess.RequestCustomConsoleCommandAsync(process, run, command, cancellationToken);
            return null;
        }
        var port = options.EffectiveManagementPort ?? throw new InvalidOperationException("The RCON management port is unavailable.");
        var password = ReadPassword(data, run.ProfileId, run.ExecutablePath, options)
            ?? throw new InvalidOperationException("Save the RCON password for this setup first.");
        WindowsRconEndpoint.RequirePrivateListener(port, process.Id);
        var reply = await FactorioRcon.ExecuteAsync(port, password, command, stopping, cancellationToken,
            connection => WindowsRconEndpoint.RequireManagedConnection(connection, port, process, run));
        return ServerLogSanitizer.Protect(ServerLogSanitizer.Clean(reply.Replace(password, "[redacted]", StringComparison.Ordinal)),
            "Console", ServerLogAudience.Host, false);
    }

    public static async Task<GameStopResult> StopAsync(LocalData data, Process process, ManagedRun run)
    {
        if (run.CustomExecutable?.Template.StopCommand is not { Length: > 0 } command)
            return new("CustomStopUnavailable",
                "This template has no graceful Stop command. Stop the game using its own controls.", 1);
        // A server can exit before the command receipt reaches the Host.
        // Retain the verified process handle so its exit code stays readable.
        var handle = process.Handle;
        await SendAsync(data, process, run, command, stopping: true, CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return new("CustomStopUnconfirmed", "The managed server did not exit after the configured command.", 1);
        }
        var exitCode = WindowsConsoleProcess.ExitCode(handle);
        return exitCode == 0
            ? new("CustomExecutableStopped", "The managed server exited after its graceful Stop command.", 0)
            : new("CustomExecutableStopFailed", "The managed server exited with a nonzero status.", exitCode);
    }

    internal static bool IsLocalPath(string? path) => path is { Length: > 0 and <= 4096 } &&
        Path.IsPathFullyQualified(path) && !path.StartsWith("\\\\", StringComparison.Ordinal) &&
        !path.StartsWith("//", StringComparison.Ordinal) && !path.Any(char.IsControl);

    internal static bool IsScriptHost(string path) => Path.GetFileName(path).ToUpperInvariant() is
        "CMD.EXE" or "POWERSHELL.EXE" or "PWSH.EXE" or "WSCRIPT.EXE" or "CSCRIPT.EXE" or "MSHTA.EXE";
}
