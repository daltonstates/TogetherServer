using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace TogetherServer;

public sealed record CustomConsoleRequest(Guid OperationId, string Command);
public sealed record CustomConsoleResult(bool Ok, string Code, string Message, string? Reply = null);
public sealed record TemplateRconPasswordRequest(string Password);

public sealed partial class HostManager
{
    private static bool HasCustomCapturedLog(ManagedRun run) =>
        run.Kind == GameKinds.Custom && run.CustomExecutable?.Template.LogSource is "Console" or "File";

    public async Task<ActionResult> SetTemplateRconPasswordAsync(Guid profileId, string? password)
    {
        await gate.WaitAsync();
        try
        {
            var profile = settings.Profiles.SingleOrDefault(item => item.Id == profileId);
            if (profile is null || CustomExecutableServer.CredentialFile(profile) is not { } file)
                return Result(false, "TemplateRconUnavailable", "Save an executable Custom server with RCON first.");
            if (!CustomExecutableServer.ValidPassword(password))
                return Result(false, "InvalidTemplateRconPassword", "Enter a single-line RCON password of at most 128 characters.");
            data.SaveProtected(file, JsonSerializer.SerializeToUtf8Bytes(password));
            return Result(true, "TemplateRconPasswordSaved", "The RCON password is stored in Windows protected storage for this setup.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return Result(false, "TemplateRconPasswordUnavailable", "Windows could not store the RCON password.");
        }
        finally { gate.Release(); }
    }

    public async Task<CustomConsoleResult> SendCustomConsoleCommandAsync(Guid profileId,
        CustomConsoleRequest request, CancellationToken cancellationToken)
    {
        if (request.OperationId == Guid.Empty || !CustomConsoleCommand.IsValid(request.Command))
            return new(false, "InvalidConsoleCommand", "Enter a single game command of at most 1024 characters for the current run.");

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (data.Recovery.LifecycleBlocked)
                return new(false, "DataRecoveryRequired", "Review local data recovery before sending console commands.");
            var profile = settings.Profiles.SingleOrDefault(item => item.Id == profileId);
            var run = runs.SingleOrDefault(item => item.ProfileId == profileId);
            if (run is not null && run.OperationId != request.OperationId)
                return new(false, "ManagedRunChanged", "The running server changed. Reopen its current console.");
            if (profile is not { Kind: GameKinds.Custom, CustomExecutable: not null } ||
                run is not { Kind: GameKinds.Custom, StopRequestedUtc: null, CustomExecutable: { Template: { } template } } ||
                template.CommandTransport == "None")
                return new(false, "CustomConsoleUnavailable", "This server has no active command transport.");
            if (Identity(run) != "Matched")
                return new(false, "ManagedRunChanged", "The exact server process could not be verified. Reopen its current console.");

            cancellationToken.ThrowIfCancellationRequested();
            if (template.StopCommand?.Trim().Equals(request.Command.Trim(), StringComparison.OrdinalIgnoreCase) == true)
            {
                var result = await StopUnderGateAsync(profileId, null);
                return new(result.Ok, result.Code, result.Message);
            }

            using var process = Process.GetProcessById(run.ProcessId!.Value);
            if (!WindowsConsoleProcess.MatchesRecordedProcess(process, run.ProcessId, run.StartTimeUtcTicks, run.ExecutablePath))
                return new(false, "ManagedRunChanged", "The exact server process could not be verified.");
            var reply = await CustomExecutableServer.SendAsync(data, process, run, request.Command,
                stopping: false, cancellationToken);
            return new(true, "ConsoleCommandSent", "Command sent to the managed server.", reply);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SocketException or
                                   ArgumentException or InvalidOperationException or Win32Exception or
                                   CryptographicException or TimeoutException or OperationCanceledException or
                                   NotSupportedException)
        {
            return new(false, "ConsoleDispatchUnconfirmed",
                "Console dispatch could not be confirmed. Check the server log before sending the command again.");
        }
        finally { gate.Release(); }
    }

    private static bool SameTemplateBinding(CustomExecutableOptions? first, CustomExecutableOptions? second)
    {
        if (first is null || second is null) return first is null && second is null;
        return first.ManagementPort == second.ManagementPort &&
            string.Equals(first.WorkingDirectory, second.WorkingDirectory, StringComparison.OrdinalIgnoreCase) &&
            JsonSerializer.SerializeToUtf8Bytes(first.Template).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(second.Template));
    }
}
