using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using TogetherServer;

if (MinecraftConsoleCapture.IsCommand(args))
    return await MinecraftConsoleCapture.RunAsync(args);

var executableOnly = args is ["--executable-template-only", "--allow-interactive-tests"];
if (args.Length != 0 && !executableOnly)
    throw new ArgumentException("The executable-only journey requires --executable-template-only --allow-interactive-tests on a dedicated Windows runner.");

var root = Path.GetFullPath("local-data/custom-checks/" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var passed = 0;
var failed = 0;

void Report(string message)
{
    File.AppendAllText(Path.Combine(root, "results.txt"), message + Environment.NewLine);
    try { Console.WriteLine(message); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    { /* Native console input can invalidate the inherited output handle. */ }
}

async Task Check(string name, Func<Task> test)
{
    try { await test(); Report("PASS " + name); passed++; }
    catch (Exception ex) { Report("FAIL " + name + ": " + ex); failed++; }
}

async Task CheckExecutableTransports()
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The Custom console journey requires Windows.");
    await Check("native executable Custom stdin, reattachment and file logs", () => CustomExecutableJourney.RunAsync(root));
    await Check("native Windows console command and graceful Stop", () => CustomExecutableJourney.RunWindowsConsoleAsync(root));
    await Check("private RCON command and graceful Stop", () => CustomExecutableJourney.RunRconAsync(root));
}

if (executableOnly)
{
    await CheckExecutableTransports();
    Report($"Executable Custom native checks: {passed} passed, {failed} failed.");
    return failed == 0 ? 0 : 1;
}

void Require(bool value, string message) { if (!value) throw new Exception(message); }
int FreePort()
{
    var properties = IPGlobalProperties.GetIPGlobalProperties();
    var udp = properties.GetActiveUdpListeners()
        .Select(endpoint => endpoint.Port).ToHashSet();
    var tcp = properties.GetActiveTcpListeners()
        .Select(endpoint => endpoint.Port).ToHashSet();
    for (var attempt = 0; attempt < 100; attempt++)
    {
        var port = Random.Shared.Next(35000, 59000);
        if (!udp.Contains(port) && !tcp.Contains(port + 1)) return port;
    }
    throw new Exception("No unused declared UDP/TCP port pair found in the Windows port tables.");
}

ServerProfile Profile(string name, int port)
{
    var directory = Path.Combine(root, name);
    Directory.CreateDirectory(directory);
    return new ServerProfile
    {
        Kind = GameKinds.Custom,
        Name = name,
        ServerName = name,
        WorldId = name,
        WorldDirectory = directory,
        GamePort = port,
        ExecutablePath = "",
        Custom = new CustomGameOptions
        {
            GameName = "Synthetic custom game",
            PrimaryProtocol = "UDP",
            AdditionalPorts = [new("TCP", port + 1, "Query")]
        }
    };
}

CustomScriptBundle Scripts(string status = "") => new(
    """
    if ($env:TOGETHERSERVER_MANAGED_PID -ne [string]$PID) { exit 19 }
    try { [IO.File]::WriteAllText([IO.Path]::Combine($env:TOGETHERSERVER_WORKING_DIRECTORY, ("start-entered-" + $env:TOGETHERSERVER_OPERATION_ID + ".phase")), 'entered') } catch { }
    $stop = Join-Path $env:TOGETHERSERVER_WORKING_DIRECTORY ("stop-" + $env:TOGETHERSERVER_OPERATION_ID + ".signal")
    while (-not (Test-Path -LiteralPath $stop)) { Start-Sleep -Milliseconds 100 }
    try { [IO.File]::WriteAllText([IO.Path]::Combine($env:TOGETHERSERVER_WORKING_DIRECTORY, ("stop-observed-" + $env:TOGETHERSERVER_OPERATION_ID + ".phase")), 'observed') } catch { }
    Remove-Item -LiteralPath $stop -Force -ErrorAction SilentlyContinue
    exit 0
    """,
    string.IsNullOrWhiteSpace(status) ?
    """
    @{ state = 'Ready'; detail = 'Synthetic custom status'; onlinePlayers = 0; maxPlayers = 4; players = @('Alice', 'Bob') } | ConvertTo-Json -Compress
    """ : status,
    """
    try { [IO.File]::WriteAllText([IO.Path]::Combine($env:TOGETHERSERVER_WORKING_DIRECTORY, ("stop-entered-" + $env:TOGETHERSERVER_OPERATION_ID + ".phase")), 'entered') } catch { }
    $stop = Join-Path $env:TOGETHERSERVER_WORKING_DIRECTORY ("stop-" + $env:TOGETHERSERVER_OPERATION_ID + ".signal")
    New-Item -ItemType File -Path $stop -Force | Out-Null
    try { [IO.File]::WriteAllText([IO.Path]::Combine($env:TOGETHERSERVER_WORKING_DIRECTORY, ("stop-returned-" + $env:TOGETHERSERVER_OPERATION_ID + ".phase")), 'returned') } catch { }
    """);

CustomScriptBundle ContractV2Scripts(string status = "") => Scripts(string.IsNullOrWhiteSpace(status) ?
    """
    $countPath = Join-Path $env:TOGETHERSERVER_WORKING_DIRECTORY 'players.txt'
    $count = if (Test-Path -LiteralPath $countPath) { [int](Get-Content -LiteralPath $countPath -Raw) } else { 0 }
    @{
      contractVersion = [int]$env:TOGETHERSERVER_CONTRACT_VERSION
      probeId = $env:TOGETHERSERVER_PROBE_ID
      operationId = $env:TOGETHERSERVER_OPERATION_ID
      state = 'Ready'
      detail = 'Synthetic contract v2 status'
      onlinePlayers = $count
      maxPlayers = 4
    } | ConvertTo-Json -Compress
    """ : status);

async Task<RunView> WaitForState(HostManager manager, Guid profileId, string state)
{
    // A cold hosted runner can spend the old 12-second budget on three independently
    // timed-out PowerShell probes. Ready gets a bounded 30-second startup window;
    // every probe still uses the production four-second limit and Unknown never passes.
    var readyExpected = state == "Ready";
    var budget = TimeSpan.FromSeconds(readyExpected ? 30 : 12);
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    var attempts = 0;
    var samples = new List<string>();
    RunView? view = null;
    while (elapsed.Elapsed < budget)
    {
        attempts++;
        var probe = System.Diagnostics.Stopwatch.StartNew();
        await manager.RefreshObservationsAsync();
        view = (await manager.SnapshotAsync()).Runs.Single(run => run.ProfileId == profileId);
        probe.Stop();
        if (samples.Count == 6) samples.RemoveAt(0);
        samples.Add($"{attempts}:{view.State}/{probe.ElapsedMilliseconds}ms");
        if (view.State == state) return view;
        await Task.Delay(150);
    }
    throw new Exception($"Expected {state}, last state was {view?.State}: {view?.Detail}; " +
        $"probes={attempts}; elapsedMs={elapsed.ElapsedMilliseconds}; recentSamples={string.Join(",", samples)}");
}

await Check("protected scripts are required and never authorize remote stop", async () =>
{
    using var data = new LocalData(Path.Combine(root, "lifecycle-data"));
    var games = new GameServerRegistry(data, false, PortProbeMode.ObserveOnly);
    var manager = new HostManager(data, games);
    var activeManager = manager;
    var profile = Profile("custom-lifecycle", FreePort());
    var settings = new HostSettings
    {
        MaxConcurrentServers = 2,
        AutoShutdownEnabled = true,
        IdleMinutes = 1,
        Profiles = [profile]
    };
    Require((await manager.UpdateSettingsAsync(settings)).Ok, "custom settings failed");
    Require((await manager.StartAsync(profile.Id)).Code == "CustomScriptsRequired", "start did not require scripts");
    Require((await manager.SetCustomScriptsAsync(profile.Id, new("", "", ""))).Code == "CustomScriptsInvalid",
        "blank scripts were accepted");
    Require((await manager.SetCustomScriptsAsync(profile.Id,
        new(new string('x', 65 * 1024), "Write-Output '{}'", "exit 0"))).Code == "CustomScriptsInvalid",
        "oversized scripts were accepted");
    Require((await manager.SetCustomScriptsAsync(profile.Id, Scripts())).Ok, "scripts were not saved");
    Require(data.HasCustomScripts(profile.Id), "protected script record missing");
    var protectedFile = Directory.GetFiles(Path.Combine(root, "lifecycle-data"), "custom-scripts-*.protected").Single();
    Require(!File.ReadAllText(protectedFile).Contains("Synthetic custom status", StringComparison.Ordinal),
        "script was stored as plaintext");

    Require((await manager.StartAsync(profile.Id)).Ok, "custom start failed");
    try
    {
        var ready = await WaitForState(manager, profile.Id, "Ready");
        Require(ready.OnlinePlayers == 0 && ready.MaxPlayers == 4, "script count was not displayed");
        Require(ready.PlayerNames?.SequenceEqual(["Alice", "Bob"]) == true, "script player list was not displayed");
        Require(!ready.PlayerCountTrusted, "script count was marked authoritative");
        Require(ready.AutoShutdownAtUtc is null, "untrusted custom zero count started automatic shutdown");
        Require(ready.AutoShutdownReason == "Automatic shutdown needs an owner-tested Custom setup and a current player count.",
            $"untrusted custom zero count did not explain its shutdown blocker: {ready.AutoShutdownReason}");
        using var permit = RemoteStopSafety.TryAcquire(await manager.SnapshotAsync(), profile.Id, data, games);
        Require(!permit.Allowed && permit.Code == "PlayerCountUntrusted", "custom zero count authorized Friend Stop");
        Require((await manager.SetCustomScriptsAsync(profile.Id, Scripts())).Code == "ProfileInUse",
            "running scripts were editable");
        activeManager = new HostManager(data, games);
        var reattached = await WaitForState(activeManager, profile.Id, "Ready");
        Require(reattached.State == "Ready" && reattached.OnlinePlayers == 0 && !reattached.PlayerCountTrusted,
            "a restarted Host did not reattach the exact custom Start wrapper safely");
    }
    finally
    {
        Guid? cleanupOperationId = null;
        try { cleanupOperationId = data.LoadRuns().FirstOrDefault(run => run.ProfileId == profile.Id)?.OperationId; }
        catch { /* Optional fixture diagnostics cannot prevent the ordinary Stop. */ }
        var cleanupWatch = System.Diagnostics.Stopwatch.StartNew();
        var stopped = await activeManager.StopAsync(profile.Id);
        cleanupWatch.Stop();
        if (!stopped.Ok)
        {
            bool PhaseRecorded(string phase) => cleanupOperationId is { } operationId &&
                File.Exists(Path.Combine(profile.WorldDirectory, phase + "-" + operationId.ToString("D") + ".phase"));
            // Report only this synthetic operation's phase presence and elapsed
            // time. Diagnostics never retry Stop or alter its timeout/outcome.
            Require(false, $"custom cleanup failed: {stopped.Code} {stopped.Message}; " +
                $"elapsedMs={cleanupWatch.ElapsedMilliseconds}; startEntered={PhaseRecorded("start-entered")}; " +
                $"stopEntered={PhaseRecorded("stop-entered")}; stopReturned={PhaseRecorded("stop-returned")}; " +
                $"stopObserved={PhaseRecorded("stop-observed")}");
        }
    }
    Require((await activeManager.UpdateSettingsAsync(new HostSettings { Profiles = [] })).Ok, "profile removal failed");
    Require(!data.HasCustomScripts(profile.Id), "removing a custom profile retained its protected scripts");
});

await Check("invalid status fails closed and local stop remains available", async () =>
{
    using var data = new LocalData(Path.Combine(root, "invalid-status-data"));
    var manager = new HostManager(data, new GameServerRegistry(data, false, PortProbeMode.ObserveOnly));
    var profile = Profile("invalid-status", FreePort());
    Require((await manager.UpdateSettingsAsync(new HostSettings { Profiles = [profile] })).Ok, "settings failed");
    Require((await manager.SetCustomScriptsAsync(profile.Id, Scripts("Write-Output 'not json'"))).Ok, "scripts failed");
    Require((await manager.StartAsync(profile.Id)).Ok, "start failed");
    try
    {
        var unknown = await WaitForState(manager, profile.Id, "Unknown");
        Require(unknown.OnlinePlayers is null && !unknown.PlayerCountTrusted, "invalid status did not fail closed");
    }
    finally
    {
        var stopped = await manager.StopAsync(profile.Id);
        Require(stopped.Ok, $"local custom Stop failed: {stopped.Code} {stopped.Message}");
    }

    Require((await manager.SetCustomScriptsAsync(profile.Id,
        Scripts("Write-Output ('x' * (64 * 1024 + 1))"))).Ok, "oversized-output scripts failed");
    Require((await manager.StartAsync(profile.Id)).Ok, "oversized-output start failed");
    try
    {
        var oversized = await WaitForState(manager, profile.Id, "Unknown");
        Require(oversized.Detail.Contains("too much output", StringComparison.OrdinalIgnoreCase),
            "oversized status output did not fail closed");
    }
    finally
    {
        var stopped = await manager.StopAsync(profile.Id);
        Require(stopped.Ok, $"oversized-output Stop failed: {stopped.Code} {stopped.Message}");
    }

    Require((await manager.SetCustomScriptsAsync(profile.Id,
        Scripts("Start-Sleep -Seconds 8"))).Ok, "timeout scripts failed");
    Require((await manager.StartAsync(profile.Id)).Ok, "timeout start failed");
    var timeoutWatch = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        var timedOut = await WaitForState(manager, profile.Id, "Unknown");
        Require(timedOut.Detail.Contains("4 seconds", StringComparison.OrdinalIgnoreCase) &&
            timeoutWatch.Elapsed < TimeSpan.FromSeconds(7), "status timeout was not bounded near four seconds");
    }
    finally
    {
        var stopped = await manager.StopAsync(profile.Id);
        Require(stopped.Ok, $"timeout cleanup failed: {stopped.Code} {stopped.Message}");
    }

    Require((await manager.SetCustomScriptsAsync(profile.Id, Scripts("""
        $phasePrefix = [IO.Path]::Combine($env:TOGETHERSERVER_WORKING_DIRECTORY, ('status-' + $env:TOGETHERSERVER_OPERATION_ID))
        [IO.File]::WriteAllText(($phasePrefix + '-entered.phase'), 'entered')
        $childInfo = [Diagnostics.ProcessStartInfo]::new()
        $childInfo.FileName = [IO.Path]::Combine($env:SystemRoot, 'System32\WindowsPowerShell\v1.0\powershell.exe')
        $childInfo.Arguments = '-NoLogo -NoProfile -NonInteractive -Command "Start-Sleep -Seconds 30"'
        $childInfo.UseShellExecute = $false
        $childInfo.CreateNoWindow = $true
        [IO.File]::WriteAllText(($phasePrefix + '-child-start-entered.phase'), 'entered')
        try { $child = [Diagnostics.Process]::Start($childInfo) }
        catch {
            [IO.File]::WriteAllText(($phasePrefix + '-child-start-failed.phase'), 'failed')
            throw
        }
        [IO.File]::WriteAllText(($phasePrefix + '-child-start-returned.phase'), 'returned')
        [IO.File]::WriteAllText(($phasePrefix + '-pid-write-entered.phase'), 'entered')
        try { [IO.File]::WriteAllText(($phasePrefix + '.pid'), [string]$child.Id) }
        catch {
            [IO.File]::WriteAllText(($phasePrefix + '-pid-write-failed.phase'), 'failed')
            throw
        }
        [IO.File]::WriteAllText(($phasePrefix + '-pid-write-returned.phase'), 'returned')
        [Threading.Thread]::Sleep(30000)
        """))).Ok, "descendant timeout scripts failed");
    Require((await manager.StartAsync(profile.Id)).Ok, "descendant timeout start failed");
    var descendantRun = data.LoadRuns().Single(run => run.ProfileId == profile.Id);
    var childPhasePrefix = Path.Combine(profile.WorldDirectory, "status-" + descendantRun.OperationId.ToString("D"));
    var childPidPath = childPhasePrefix + ".pid";
    RunView? descendantStatus = null;
    bool DescendantPhase(string phase) => File.Exists(childPhasePrefix + "-" + phase + ".phase");
    string DescendantDiagnostics() =>
        $"source={descendantStatus?.PlayerObservationSource ?? "None"}; state={descendantStatus?.State ?? "None"}; " +
        $"operationMatches={descendantStatus?.RunOperationId == descendantRun.OperationId}; elapsedMs={timeoutWatch.ElapsedMilliseconds}; " +
        $"countUnknown={descendantStatus?.OnlinePlayers is null}; trusted={descendantStatus?.PlayerCountTrusted == true}; " +
        $"startEntered={File.Exists(Path.Combine(profile.WorldDirectory, "start-entered-" + descendantRun.OperationId.ToString("D") + ".phase"))}; " +
        $"statusEntered={DescendantPhase("entered")}; childStartEntered={DescendantPhase("child-start-entered")}; " +
        $"childStartReturned={DescendantPhase("child-start-returned")}; childStartFailed={DescendantPhase("child-start-failed")}; " +
        $"pidWriteEntered={DescendantPhase("pid-write-entered")}; pidWriteReturned={DescendantPhase("pid-write-returned")}; " +
        $"pidWriteFailed={DescendantPhase("pid-write-failed")}; pidRecorded={File.Exists(childPidPath)}";
    timeoutWatch.Restart();
    try
    {
        descendantStatus = await WaitForState(manager, profile.Id, "Unknown");
        Require(descendantStatus.PlayerObservationSource == "CustomStatusTimedOut" &&
            descendantStatus.RunOperationId == descendantRun.OperationId &&
            descendantStatus.OnlinePlayers is null && !descendantStatus.PlayerCountTrusted &&
            descendantStatus.Detail.Contains("4 seconds", StringComparison.OrdinalIgnoreCase) &&
            timeoutWatch.Elapsed < TimeSpan.FromSeconds(7),
            "a descendant retaining redirected handles defeated the status timeout; " + DescendantDiagnostics());
        // Timeout begins before PowerShell enters this fixture. Missing PID is
        // still a failure, but the receipts distinguish the last completed
        // setup phase from a descendant that survived the exact tree cleanup.
        Require(File.Exists(childPidPath), "status descendant PID was not recorded; " + DescendantDiagnostics());
        Require(new FileInfo(childPidPath).Length is > 0 and <= 32,
            "status descendant PID receipt exceeded its fixed bound; " + DescendantDiagnostics());
        Require(int.TryParse(File.ReadAllText(childPidPath).Trim(), out var childPid) && childPid > 0,
            "status descendant PID receipt was invalid; " + DescendantDiagnostics());
        await Task.Delay(200);
        try
        {
            using var child = System.Diagnostics.Process.GetProcessById(childPid);
            Require(child.HasExited, "timed-out status descendant was left running; " + DescendantDiagnostics());
        }
        catch (ArgumentException) { /* Process is gone. */ }
    }
    finally
    {
        var stopped = await manager.StopAsync(profile.Id);
        Require(stopped.Ok, $"descendant timeout cleanup failed: {stopped.Code} {stopped.Message}; " + DescendantDiagnostics());
    }
});

await Check("script count cannot replace a conflicting server", async () =>
{
    using var data = new LocalData(Path.Combine(root, "conflict-data"));
    var manager = new HostManager(data, new GameServerRegistry(data, false, PortProbeMode.ObserveOnly));
    var port = FreePort();
    var running = Profile("custom-running", port);
    var requested = Profile("custom-requested", port);
    Require((await manager.UpdateSettingsAsync(new HostSettings { MaxConcurrentServers = 2, Profiles = [running, requested] })).Ok,
        "settings failed");
    Require((await manager.SetCustomScriptsAsync(running.Id, Scripts())).Ok, "running scripts failed");
    Require((await manager.SetCustomScriptsAsync(requested.Id, Scripts())).Ok, "requested scripts failed");
    Require((await manager.StartAsync(running.Id)).Ok, "first start failed");
    try
    {
        await WaitForState(manager, running.Id, "Ready");
        var conflict = await manager.StartAsync(requested.Id);
        Require(conflict.Code == "PortConflict" && conflict.PortConflicts is [{ CanReplace: false }],
            "custom conflict was incorrectly replaceable");
        var replace = await manager.ReplaceEmptyPortConflictsAndStartAsync(requested.Id);
        Require(replace.Code == "PortConflictProtected", "custom scripted count authorized replacement");
    }
    finally
    {
        var stopped = await manager.StopAsync(running.Id);
        Require(stopped.Ok, $"conflict cleanup failed: {stopped.Code} {stopped.Message}");
    }
});

await Check("operation-scoped Stop survives an immediate Custom start race", async () =>
{
    using var data = new LocalData(Path.Combine(root, "immediate-stop-data"));
    var manager = new HostManager(data, new GameServerRegistry(data, false, PortProbeMode.ObserveOnly));
    var profile = Profile("custom-immediate-stop", FreePort());
    Require((await manager.UpdateSettingsAsync(new HostSettings { Profiles = [profile] })).Ok,
        "settings failed");
    Require((await manager.SetCustomScriptsAsync(profile.Id, Scripts())).Ok, "scripts failed");
    var operationIds = new HashSet<Guid>();

    for (var attempt = 0; attempt < 5; attempt++)
    {
        var started = await manager.StartAsync(profile.Id);
        Require(started.Ok, $"immediate start {attempt + 1} failed: {started.Code}");
        try
        {
            var run = data.LoadRuns().Single(item => item.ProfileId == profile.Id);
            Require(operationIds.Add(run.OperationId), "a Custom restart reused its operation identity");
            var stopped = await manager.StopAsync(profile.Id);
            Require(stopped.Ok,
                $"immediate Stop {attempt + 1} failed: {stopped.Code} {stopped.Message}");
            Require(data.LoadRuns().All(item => item.ProfileId != profile.Id),
                "an immediately stopped Custom run remained recorded");
        }
        finally
        {
            // If an assertion fails after launch, retry the owner-provided stop
            // path so this disposable check never leaves its exact run behind.
            if (data.LoadRuns().Any(item => item.ProfileId == profile.Id))
                await manager.StopAsync(profile.Id);
        }
    }
});

await Check("owner certification enables guarded Custom lifecycle and invalidates on change", async () =>
{
    using var data = new LocalData(Path.Combine(root, "certified-lifecycle-data"));
    var games = new GameServerRegistry(data, false, PortProbeMode.ObserveOnly);
    var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-23T12:00:00Z"));
    var manager = new HostManager(data, games, clock);
    var port = FreePort();
    var profile = Profile("custom-certified", port);
    var requested = Profile("custom-replacement", port);
    Require((await manager.UpdateSettingsAsync(new HostSettings
    {
        MaxConcurrentServers = 2,
        AutoShutdownEnabled = true,
        IdleMinutes = 1,
        Profiles = [profile, requested]
    })).Ok, "certification settings failed");
    Require((await manager.SetCustomScriptsAsync(profile.Id, ContractV2Scripts())).Ok, "certification scripts failed");
    Require((await manager.SetCustomScriptsAsync(requested.Id, ContractV2Scripts())).Ok, "replacement scripts failed");
    File.WriteAllText(Path.Combine(profile.WorldDirectory, "players.txt"), "0");
    File.WriteAllText(Path.Combine(requested.WorldDirectory, "players.txt"), "0");

    try
    {
        var begun = await manager.BeginCustomCertificationAsync(profile.Id);
        Require(begun.Ok && begun.Certification.Stage == "StartingFirstRun", "certification did not begin offline");
        // Observe synthetic readiness before the manual step consumes its own fresh, bounded proof.
        await WaitForState(manager, profile.Id, "Ready");
        var firstZero = await manager.CheckCustomCertificationAsync(profile.Id);
        Require(firstZero.Ok && firstZero.Certification.Stage == "AwaitingFirstJoin",
            $"first exact zero was not observed: {firstZero.Code} {firstZero.Message} stage={firstZero.Certification.Stage}");
        File.WriteAllText(Path.Combine(profile.WorldDirectory, "players.txt"), "1");
        var firstJoin = await manager.CheckCustomCertificationAsync(profile.Id);
        Require(firstJoin.Certification.Stage == "AwaitingFirstLeave", "positive player count was not observed");
        File.WriteAllText(Path.Combine(profile.WorldDirectory, "persistent-change.txt"), "recognizable-owner-change");
        File.WriteAllText(Path.Combine(profile.WorldDirectory, "players.txt"), "0");
        var firstLeave = await manager.CheckCustomCertificationAsync(profile.Id);
        Require(firstLeave.Certification.Stage == "ConfirmFirstChange", "first return to zero was not observed");
        var restarted = await manager.ConfirmCustomCertificationAsync(profile.Id);
        Require(restarted.Ok && restarted.Certification.Stage == "AwaitingRestartReady",
            $"certification restart failed: {restarted.Code} {restarted.Message}");
        Require(File.ReadAllText(Path.Combine(profile.WorldDirectory, "persistent-change.txt")) == "recognizable-owner-change",
            "recognizable test change did not survive restart");
        await WaitForState(manager, profile.Id, "Ready");
        var secondZero = await manager.CheckCustomCertificationAsync(profile.Id);
        Require(secondZero.Certification.Stage == "AwaitingSecondJoin", "post-restart exact zero was not observed");
        File.WriteAllText(Path.Combine(profile.WorldDirectory, "players.txt"), "1");
        var secondJoin = await manager.CheckCustomCertificationAsync(profile.Id);
        Require(secondJoin.Certification.Stage == "ConfirmSecondChange", "post-restart join was not observed");
        var saved = await manager.ConfirmCustomCertificationAsync(profile.Id);
        Require(saved.Ok && saved.Certification.Stage == "AwaitingSecondLeave", "save survival confirmation failed");
        File.WriteAllText(Path.Combine(profile.WorldDirectory, "players.txt"), "0");
        var completed = await manager.CheckCustomCertificationAsync(profile.Id);
        Require(completed.Ok && completed.Code == "CustomCertificationCompleted" && completed.Certification.Certified,
            $"certification did not complete: {completed.Code} {completed.Message}");

        var protectedCertification = Directory.GetFiles(Path.Combine(root, "certified-lifecycle-data"),
            "custom-certification-*.protected").Single();
        Require(!File.ReadAllText(protectedCertification).Contains("recognizable-owner-change", StringComparison.Ordinal),
            "certification stored private test data");
        await manager.RefreshObservationsAsync();
        var certified = await manager.SnapshotAsync();
        var certifiedRun = certified.Runs.Single(run => run.ProfileId == profile.Id);
        Require(certifiedRun.PlayerCountTrusted && certifiedRun.OnlinePlayers == 0,
            "certified contract-v2 count was not authoritative");
        var reattachedManager = new HostManager(data, games, clock);
        await reattachedManager.RefreshObservationsAsync();
        var reattachedCertified = (await reattachedManager.SnapshotAsync()).Runs.Single(run => run.ProfileId == profile.Id);
        Require(reattachedCertified.PlayerCountTrusted &&
            (await reattachedManager.SnapshotAsync()).CustomCertifications![profile.Id].Certified,
            "protected certification did not survive a Host manager restart");
        using (var permit = RemoteStopSafety.TryAcquire(certified, profile.Id, data, games))
            Require(permit.Allowed, $"certified Custom Stop was denied: {permit.Code} {permit.Reason}");

        Require(certifiedRun.AutoShutdownAtUtc is not null, "certified Custom zero count did not start idle shutdown");
        clock.Advance(TimeSpan.FromMinutes(2));
        await manager.RefreshObservationsAsync();
        var automatic = await manager.MaintainIdleShutdownAsync();
        Require(automatic.Count == 1 && automatic[0].Ok,
            "certified Custom automatic shutdown failed: " + string.Join("; ", automatic.Select(item => item.Code + " " + item.Message)));

        Require((await manager.StartAsync(profile.Id)).Ok, "certified profile did not start again");
        await WaitForState(manager, profile.Id, "Ready");
        using (var staleZeroPermit = RemoteStopSafety.TryAcquire(await manager.SnapshotAsync(), profile.Id, data, games))
        {
            Require(staleZeroPermit.Allowed, "initial certified zero permit was denied");
            File.WriteAllText(Path.Combine(profile.WorldDirectory, "players.txt"), "1");
            var protectedRestart = await manager.RestartAsync(profile.Id, staleZeroPermit.StillSafe);
            Require(!protectedRestart.Ok && protectedRestart.Code == "PlayersOnlineOrUnknown",
                "a player appearing before the in-gate recheck did not block Custom restart");
        }
        File.WriteAllText(Path.Combine(profile.WorldDirectory, "players.txt"), "0");
        await manager.RefreshObservationsAsync();
        using (var permit = RemoteStopSafety.TryAcquire(await manager.SnapshotAsync(), profile.Id, data, games))
        {
            Require(permit.Allowed, "certified Custom restart permit was denied");
            var remoteRestart = await manager.RestartAsync(profile.Id, permit.StillSafe);
            Require(remoteRestart.Ok, $"certified Custom restart failed: {remoteRestart.Code} {remoteRestart.Message}");
        }
        await WaitForState(manager, profile.Id, "Ready");
        var conflict = await manager.StartAsync(requested.Id);
        Require(conflict.Code == "PortConflict" && conflict.PortConflicts is [{ CanReplace: true }],
            "certified empty Custom conflict was not replaceable");
        var replaced = await manager.ReplaceEmptyPortConflictsAndStartAsync(requested.Id);
        Require(replaced.Ok && replaced.Code == "PortConflictReplaced", "certified Custom replacement failed");
        var replacementCleanup = await manager.StopAsync(requested.Id);
        Require(replacementCleanup.Ok,
            $"replacement cleanup failed: {replacementCleanup.Code} {replacementCleanup.Message}");
        Require(data.LoadRuns().All(item => item.ProfileId != requested.Id),
            "replacement cleanup left its exact managed run recorded");

        Require((await manager.SetCustomScriptsAsync(profile.Id, ContractV2Scripts())).Ok,
            "script resave failed");
        var invalidated = (await manager.SnapshotAsync()).CustomCertifications![profile.Id];
        Require(!invalidated.Certified && invalidated.Stage == "NotCertified",
            "lifecycle-affecting script change did not invalidate certification");
    }
    finally
    {
        var cleanupFailures = new List<string>();
        foreach (var profileId in new[] { profile.Id, requested.Id })
        {
            if (!data.LoadRuns().Any(run => run.ProfileId == profileId)) continue;
            try
            {
                var stopped = await manager.StopAsync(profileId);
                if (!stopped.Ok) cleanupFailures.Add($"{stopped.Code} {stopped.Message}");
            }
            catch (Exception error) { cleanupFailures.Add(error.Message); }
        }
        var retained = data.LoadRuns().Count(run => run.ProfileId == profile.Id || run.ProfileId == requested.Id);
        Require(cleanupFailures.Count == 0 && retained == 0,
            $"certification fixture cleanup failed; retainedRuns={retained}; " + string.Join("; ", cleanupFailures));
    }
});

await Check("contract v2 rejects stale wrong and contradictory proofs", async () =>
{
    async Task Exercise(string name, string status, string expected)
    {
        using var data = new LocalData(Path.Combine(root, "contract-invalid-" + name));
        var manager = new HostManager(data, new GameServerRegistry(data, false, PortProbeMode.ObserveOnly));
        var profile = Profile("invalid-" + name, FreePort());
        Require((await manager.UpdateSettingsAsync(new HostSettings { Profiles = [profile] })).Ok, "settings failed");
        Require((await manager.SetCustomScriptsAsync(profile.Id, ContractV2Scripts(status))).Ok, "scripts failed");
        var began = await manager.BeginCustomCertificationAsync(profile.Id);
        Require(began.Ok, "certification did not begin");
        try
        {
            var checkedStep = await manager.CheckCustomCertificationAsync(profile.Id);
            Require(!checkedStep.Ok && checkedStep.Code == "CustomContractInvalid" &&
                checkedStep.Message.Contains(expected, StringComparison.OrdinalIgnoreCase),
                $"invalid {name} proof did not fail closed: {checkedStep.Code} {checkedStep.Message}");
        }
        finally
        {
            var stopped = await manager.StopAsync(profile.Id);
            Require(stopped.Ok, $"{name} cleanup failed: {stopped.Code} {stopped.Message}");
        }
    }

    await Exercise("probe", """
      @{ contractVersion = 2; probeId = 'stale'; operationId = $env:TOGETHERSERVER_OPERATION_ID; state = 'Ready'; onlinePlayers = 0 } | ConvertTo-Json -Compress
      """, "probeId");
    await Exercise("operation", """
      @{ contractVersion = 2; probeId = $env:TOGETHERSERVER_PROBE_ID; operationId = [guid]::Empty.ToString(); state = 'Ready'; onlinePlayers = 0 } | ConvertTo-Json -Compress
      """, "operationId");
    await Exercise("contradiction", """
      @{ contractVersion = 2; probeId = $env:TOGETHERSERVER_PROBE_ID; operationId = $env:TOGETHERSERVER_OPERATION_ID; state = 'Ready'; onlinePlayers = 0; players = @('Alice') } | ConvertTo-Json -Compress
      """, "contradict");
});

// These create isolated Windows consoles and belong only to the guarded release suite.
await CheckExecutableTransports();

Report($"Custom game checks: {passed} passed, {failed} failed. Data: {root}");
return failed == 0 ? 0 : 1;

sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset current = now;
    public override DateTimeOffset GetUtcNow() => current;
    public void Advance(TimeSpan by) => current = current.Add(by);
}
