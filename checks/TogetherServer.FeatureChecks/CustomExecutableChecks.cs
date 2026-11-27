using System.Buffers.Binary;
using System.Net;
using TogetherServer;

namespace TogetherServer.FeatureChecks;

internal static class CustomExecutableChecks
{
    public static async Task RunAsync(string root)
    {
        CheckEndpointEvidence();
        Require(CustomConsoleCommand.IsValid("save world") &&
            !CustomConsoleCommand.IsValid("save\nshutdown") &&
            !CustomConsoleCommand.IsValid("save\u2028shutdown") &&
            !CustomConsoleCommand.IsValid(new string('x', 1025)), "Command validation accepted an unsafe line.");
        var zero = CustomExecutableServer.QueryHealth(new(0, 8));
        Require(zero.Ok && zero.State == "Listening" && zero.OnlinePlayers == 0 && !zero.PlayerCountTrusted,
            "An executable template made zero authoritative.");
        Require(CustomExecutableServer.QueryHealth(null).OnlinePlayers is null, "A missing query became zero.");

        var directory = Path.Combine(root, "executable-custom");
        Directory.CreateDirectory(directory);
        using var data = new LocalData(Path.Combine(directory, "app"));
        var template = new ServerTemplate(1, "disposable-custom", "1", "Disposable server", [],
            44221, "TCP", [], "Console", null, "Stdin", "shutdown", "None", null);
        var profile = new ServerProfile
        {
            Kind = GameKinds.Custom, Name = "Disposable", ServerName = "Disposable", WorldId = "disposable",
            ExecutablePath = Path.Combine(directory, "NotLaunched.exe"), WorldDirectory = directory, GamePort = 44221,
            CustomExecutable = template.BindToWorkingDirectory(directory)
        };
        data.SaveSettings(new HostSettings { Profiles = [profile] });
        var operation = Guid.NewGuid();
        var log = data.NewRunLogPath(operation);
        data.SaveRuns([new ManagedRun
        {
            Kind = GameKinds.Custom, ProfileId = profile.Id, OperationId = operation, WorldId = profile.WorldId,
            WorldDirectory = profile.WorldDirectory, ExecutablePath = profile.ExecutablePath,
            LogPath = log, CustomExecutable = profile.CustomExecutable
        }]);
        File.WriteAllBytes(log, MinecraftCapturedLogFrame.Encode(new(DateTimeOffset.UtcNow, "File", "Server output", false)));
        var manager = new HostManager(data);
        var logs = new ServerLogService(data, manager);
        var host = await logs.ReadAsync(profile.Id, new(), ServerLogAudience.Host);
        Require(host.Ok && host.Records.Single().Stream == "File" && host.Records.Single().Message == "Server output",
            "The owner could not read the exact-run display log.");
        var friend = await logs.ReadAsync(profile.Id, new(), ServerLogAudience.Friend);
        Require(!friend.Ok && friend.Records.Count == 0, "Friend received executable Custom logs.");
        var stale = await manager.SendCustomConsoleCommandAsync(profile.Id, new(Guid.NewGuid(), "save"), CancellationToken.None);
        Require(!stale.Ok && stale.Code == "ManagedRunChanged", "A command for a different operation advanced toward dispatch.");
        var unproven = await manager.SendCustomConsoleCommandAsync(profile.Id, new(operation, "save"), CancellationToken.None);
        Require(!unproven.Ok && unproven.Code == "ManagedRunChanged", "A command advanced without matching process identity.");
        Require(!(await manager.SetCustomScriptsAsync(profile.Id, new("start", "status", "stop"))).Ok,
            "An executable profile accepted legacy script replacement.");

        var missing = data.LoadRuns().Single();
        missing.ProcessId = int.MaxValue;
        missing.StartTimeUtcTicks = DateTimeOffset.UtcNow.UtcTicks;
        data.SaveRuns([missing]);
        manager = new HostManager(data);
        await manager.RefreshObservationsAsync();
        var failedRun = (await manager.SnapshotAsync()).Runs.Single();
        Require(failedRun.State == "Failed" && failedRun.RunOperationId == operation && data.LoadRuns().Count == 1,
            "An unexpected executable exit released the world before owner review.");
        CheckInterruptedRecovery(data, profile, missing);
        var staleArchive = await manager.ForgetAsync(profile.Id, Guid.NewGuid());
        Require(staleArchive.Code == "CustomExitReviewRequired" && data.LoadRuns().Count == 1,
            "A confirmation for another run released this world.");
        data.SaveSettings(new HostSettings());
        manager = new HostManager(data);
        var orphan = (await manager.SnapshotAsync()).Runs.Single();
        Require(orphan.State == "Failed" && orphan.RunOperationId == operation,
            "Recovery could not identify the exited run once its profile was unavailable.");
        Require((await manager.ForgetAsync(profile.Id, operation)).Ok && data.LoadRuns().Count == 0,
            "Exact owner confirmation could not archive the exited run.");
        data.SaveSettings(new HostSettings { Profiles = [profile] });
        manager = new HostManager(data);
        var retained = await new ServerLogService(data, manager).ReadAsync(profile.Id, new(), ServerLogAudience.Host);
        Require(retained.Ok && retained.SourceState == ServerLogSourceStates.Ended && retained.Records.Count == 1,
            "The owner lost retained output for a previously captured Custom run.");
        CheckCredentialBinding(data, profile, template, directory);
    }

    private static void CheckCredentialBinding(LocalData data, ServerProfile profile, ServerTemplate template, string directory)
    {
        profile.CustomExecutable = (template with
        {
            CommandTransport = "Rcon",
            DefaultManagementPort = 44222
        }).BindToWorkingDirectory(directory);
        var first = CustomExecutableServer.CredentialFile(profile);
        Require(first is not null && CustomExecutableServer.Ports(profile.GamePort, profile.CustomExecutable).Count == 2,
            "RCON credential scope or port declaration is unavailable.");
        profile.CustomExecutable = profile.CustomExecutable with { ManagementPort = 44223 };
        Require(CustomExecutableServer.CredentialFile(profile) != first, "Changing the management port reused a protected credential binding.");
        Require(!data.HasProtected(first!), "The test unexpectedly created credential material.");
    }

    private static void CheckInterruptedRecovery(LocalData data, ServerProfile profile, ManagedRun prior)
    {
        var settings = new HostSettings { Profiles = [profile] };
        StartupRecoveryService CreateRecovery() =>
            new(data, [prior], profile.ExecutablePath, registerWindowsRestart: false);
        _ = CreateRecovery();
        foreach (var state in new[] { "Running", "Listening" })
        {
            var recovery = CreateRecovery();
            var active = new RunView(profile.Id, state, state, prior.ProcessId, RunOperationId: prior.OperationId);
            var item = recovery.View([active], settings).Items.Single();
            Require(item.State == "Reattached" && !item.CanResume,
                "An attached executable Custom run was shown as unresolved after restart.");
        }
        var failed = new RunView(profile.Id, "Failed", "Recorded executable exited.", prior.ProcessId,
            RunOperationId: prior.OperationId);
        var exited = CreateRecovery().View([failed], settings).Items.Single();
        Require(exited.State == "Needs review" && !exited.CanResume,
            "Recovery offered Resume before the owner reviewed an exited executable run.");
    }

    private static void CheckEndpointEvidence()
    {
        const int processId = 17;
        const int port = 27015;
        const int source = 54111;
        var row = new WindowsRconEndpoint.EndpointRow(IPAddress.Loopback, port, IPAddress.Any, 0, 2, processId);
        Require(WindowsRconEndpoint.IsPrivateListener([row], port, processId), "A verified private listener was rejected.");
        Require(!WindowsRconEndpoint.IsPrivateListener([row, row with { LocalAddress = IPAddress.IPv6Any }], port, processId),
            "An IPv6 wildcard listener did not block private RCON.");
        Require(!WindowsRconEndpoint.IsPrivateListener([row with { ProcessId = 99 }], port, processId),
            "Another process's private listener was accepted.");

        var table = new byte[28];
        BinaryPrimitives.WriteInt32LittleEndian(table, 1);
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(4), 5);
        IPAddress.Loopback.GetAddressBytes().CopyTo(table, 8);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(12), port);
        IPAddress.Loopback.GetAddressBytes().CopyTo(table, 16);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(20), source);
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(24), processId);
        var rows = WindowsRconEndpoint.ParseRows(table, ipv6: false);
        Require(WindowsRconEndpoint.HasManagedConnection(rows, source, port, processId) &&
            !WindowsRconEndpoint.HasManagedConnection(rows, source + 1, port, processId) &&
            !WindowsRconEndpoint.HasManagedConnection(rows, source, port, processId + 1),
            "The established socket did not require both ports and exact server ownership.");
    }

    private static void Require(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }
}
