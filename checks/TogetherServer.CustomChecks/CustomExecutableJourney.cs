using System.ComponentModel;
using System.Diagnostics;
using TogetherServer;

// Native Windows acceptance for the guarded release suite. This fixture opens
// no listener and receives only a disposable working directory and test argv.
internal static class CustomExecutableJourney
{
    private const string FixtureName = "TogetherServer.Fixture";
    private const string RelativeLog = "logs/fixture.log";

    internal static async Task RunAsync(string root)
    {
        CustomConsoleFileSource.RequireUnlinkedDirectories(Path.Combine(root, "verify-parent"));
        var testRoot = Directory.CreateDirectory(Path.Combine(root, "executable-template")).FullName;
        var fixture = CopyFixture(testRoot);
        var working = Directory.CreateDirectory(Path.Combine(testRoot, "synthetic working folder")).FullName;
        var save = Directory.CreateDirectory(Path.Combine(testRoot, "separate synthetic save")).FullName;
        var nonce = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(working, ".synthetic-custom-template"), nonce);
        Directory.CreateDirectory(Path.Combine(working, "logs"));
        File.WriteAllText(Path.Combine(working, RelativeLog), "synthetic pre-run file bytes\n");
        Directory.CreateDirectory(Path.Combine(save, "logs"));
        File.WriteAllText(Path.Combine(save, RelativeLog), "synthetic save folder decoy\n");

        var port = AvailablePort();
        var template = new ServerTemplate(1, "synthetic-native-custom", "1", "Synthetic executable fixture",
            ["--synthetic-template-console", "{worldId}", nonce, "console"], port, "TCP", [],
            "Console", null, "Stdin", "fixture stop", "None", null);
        var profile = new ServerProfile
        {
            Kind = GameKinds.Custom,
            Name = "Synthetic executable fixture",
            WorldId = "Synthetic World With Spaces",
            WorldDirectory = save,
            ExecutablePath = fixture,
            GamePort = port,
            CustomExecutable = template.Bind(working)
        };
        var settings = new HostSettings { Profiles = [profile], AutoShutdownEnabled = true };
        var dataRoot = Path.Combine(testRoot, "state");
        var data = new LocalData(dataRoot);
        var recorded = new List<ManagedRun>();
        try
        {
            var manager = Manager(data);
            await SaveAsync(manager, settings);
            var first = await StartAsync(manager, data, profile.Id, recorded);
            var firstLogs = new ServerLogService(data, manager);
            await WaitForLogsAsync(firstLogs, first, result => Has(result, "Stdout", "synthetic startup console") &&
                Has(result, "Stderr", "synthetic stderr startup"));

            // Use the persisted settings/run files and an independent manager.
            // The fixture and its exact capture helper stay running across this boundary.
            data.Dispose();
            data = new LocalData(dataRoot);
            manager = Manager(data);
            await manager.RefreshObservationsAsync();
            var reattached = (await manager.SnapshotAsync()).Runs.Single(run => run.ProfileId == profile.Id);
            Require(reattached.RunOperationId == first.OperationId && reattached.ProcessId == first.ProcessId &&
                reattached.OnlinePlayers is null && !reattached.PlayerCountTrusted && reattached.AutoShutdownAtUtc is null,
                "the reloaded manager lost exact identity or gave a process-only result occupancy authority");

            firstLogs = new ServerLogService(data, manager);
            await SendAsync(manager, first, "fixture first");
            await WaitForLogsAsync(firstLogs, first, result => Has(result, "Stdout", "synthetic echo first"));
            await SendAsync(manager, first, "fixture overlong");
            var bounded = await WaitForLogsAsync(firstLogs, first, result => result.Records.Any(line =>
                line.Stream == "Stdout" && line.Message.StartsWith("synthetic oversized line ", StringComparison.Ordinal)));
            Require(bounded.Records.All(line => line.Message.Length <= 2048) && bounded.Records.Any(line =>
                line.Message.StartsWith("synthetic oversized line ", StringComparison.Ordinal) &&
                line.Message.EndsWith("[truncated]", StringComparison.Ordinal)),
                "an overlong console record escaped the bounded run-log adapter");
            var friendLogs = await firstLogs.ReadAsync(profile.Id, new(), ServerLogAudience.Friend);
            Require(!friendLogs.Ok && friendLogs.Code == "CustomRemoteLogsUnavailable" && friendLogs.Records.Count == 0,
                "the Host-only Custom log appeared in the Friend projection");
            await StopAsync(manager, data, first, working, "console", nonce);

            settings = data.LoadSettings();
            profile = settings.Profiles.Single();
            profile.CustomExecutable = (template with
            {
                Arguments = ["--synthetic-template-console", "{worldId}", nonce, "file"],
                LogSource = "File",
                LogFile = RelativeLog
            }).Bind(working);
            await SaveAsync(manager, settings);
            var second = await StartAsync(manager, data, profile.Id, recorded);
            Require(second.OperationId != first.OperationId, "a second start reused the previous operation");
            var fileLogs = new ServerLogService(data, manager);
            await WaitForLogsAsync(fileLogs, second, result => Has(result, "File", "synthetic startup file"));
            var stale = await manager.SendCustomConsoleCommandAsync(profile.Id,
                new(first.OperationId, "fixture stale"), CancellationToken.None);
            Require(!stale.Ok && stale.Code == "ManagedRunChanged", "an earlier operation ID dispatched a command");
            await SendAsync(manager, second, "fixture later");
            var currentFile = await WaitForLogsAsync(fileLogs, second, result => Has(result, "File", "synthetic echo later"));
            Require(currentFile.Records.All(line => line.Stream == "File") &&
                !currentFile.Records.Any(line => line.Message is "synthetic pre-run file bytes" or
                    "synthetic save folder decoy" or "synthetic stderr startup" or "synthetic unexpected stale command"),
                "file capture included pre-run bytes, another source, or a command for the earlier operation");
            await StopAsync(manager, data, second, working, "file", nonce);
        }
        catch (Exception failure)
        {
            try
            {
                foreach (var run in data.LoadRuns().Where(run => run.ProfileId == profile.Id)
                    .Concat(recorded).DistinctBy(run => run.OperationId))
                {
                    // Only exact children of this disposable journey qualify for cleanup.
                    await AwaitExactExitAsync(run.ProcessId, run.StartTimeUtcTicks, fixture, cleanup: true);
                    await AwaitExactExitAsync(run.ConsoleCaptureProcessId, run.ConsoleCaptureStartTimeUtcTicks,
                        run.ConsoleCaptureExecutablePath, cleanup: true);
                }
            }
            catch (Exception cleanupFailure) { throw new AggregateException(failure, cleanupFailure); }
            throw;
        }
        finally { data.Dispose(); }
    }

    private static HostManager Manager(LocalData data) => new(data, new GameServerRegistry(data, false, PortProbeMode.ObserveOnly));

    private static async Task SaveAsync(HostManager manager, HostSettings settings)
    {
        var saved = await manager.UpdateSettingsAsync(settings);
        Require(saved.Ok, $"synthetic executable settings were rejected ({saved.Code})");
    }

    private static async Task<ManagedRun> StartAsync(HostManager manager, LocalData data, Guid profileId, List<ManagedRun> recorded)
    {
        var started = await manager.StartAsync(profileId);
        var run = data.LoadRuns().SingleOrDefault(item => item.ProfileId == profileId);
        if (run is not null) recorded.Add(run);
        Require(started.Ok, $"synthetic executable launch did not succeed ({started.Code})");
        if (run is not { ProcessId: > 0, StartTimeUtcTicks: > 0, ConsoleCaptureProcessId: > 0,
                ConsoleCaptureStartTimeUtcTicks: > 0 } || run.ProcessId == run.ConsoleCaptureProcessId || run.OperationId == Guid.Empty)
            throw new InvalidOperationException("game and capture helper did not record distinct exact identities");
        return run;
    }

    private static async Task SendAsync(HostManager manager, ManagedRun run, string command)
    {
        var sent = await manager.SendCustomConsoleCommandAsync(run.ProfileId, new(run.OperationId, command), CancellationToken.None);
        Require(sent.Ok && sent.Code == "ConsoleCommandSent", $"synthetic stdin dispatch did not acknowledge ({sent.Code})");
    }

    private static async Task<ServerLogResult> WaitForLogsAsync(ServerLogService logs, ManagedRun run, Func<ServerLogResult, bool> condition)
    {
        var time = Stopwatch.StartNew();
        ServerLogResult? last = null;
        while (time.Elapsed < TimeSpan.FromSeconds(15))
        {
            last = await logs.ReadAsync(run.ProfileId, new(Limit: 100), ServerLogAudience.Host);
            if (last.Ok && last.SourceState == ServerLogSourceStates.Active && run.OperationId.ToString("N") == last.RunId && condition(last))
                return last;
            await Task.Delay(150);
        }
        throw new InvalidOperationException($"the exact active run did not display the expected fixture log ({last?.Code})");
    }

    private static bool Has(ServerLogResult result, string stream, string message) =>
        result.Records.Any(line => line.Stream == stream && line.Message == message);

    private static async Task StopAsync(HostManager manager, LocalData data, ManagedRun run, string working, string mode, string nonce)
    {
        var stopped = await manager.StopAsync(run.ProfileId);
        Require(stopped.Ok, $"synthetic executable graceful Stop failed ({stopped.Code})");
        Require(data.LoadRuns().All(item => item.OperationId != run.OperationId), "the stopped operation remained recorded as active");
        Require(File.ReadAllText(Path.Combine(working, $"{mode}.stopped")) == nonce,
            "the exact working-directory fixture did not record graceful exit");
        await AwaitExactExitAsync(run.ProcessId, run.StartTimeUtcTicks, run.ExecutablePath);
        await AwaitExactExitAsync(run.ConsoleCaptureProcessId, run.ConsoleCaptureStartTimeUtcTicks, run.ConsoleCaptureExecutablePath);
    }

    private static async Task AwaitExactExitAsync(int? id, long? startedTicks, string path, bool cleanup = false)
    {
        if (id is null) return;
        if (id <= 0 || id == Environment.ProcessId || startedTicks is not > 0 || string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("a disposable process could not be identified conclusively");

        Process child;
        try { child = Process.GetProcessById(id.Value); }
        catch (ArgumentException) { return; }
        using (child)
        {
            try
            {
                if (child.HasExited || child.StartTime.ToUniversalTime().Ticks != startedTicks.Value) return;
                _ = child.SafeHandle;
                Require(string.Equals(child.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase),
                    "the disposable process executable could not be verified");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(cleanup ? 3 : 10));
                try { await child.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException) when (cleanup && timeout.IsCancellationRequested)
                {
                    if (!child.HasExited) child.Kill();
                    using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await child.WaitForExitAsync(exit.Token);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception && child.HasExited) { }
        }
    }

    private static string CopyFixture(string root)
    {
        var source = Path.GetFullPath("src/TogetherServer.Fixture/bin/Release/net10.0");
        var destination = Directory.CreateDirectory(Path.Combine(root, "fixture application")).FullName;
        foreach (var suffix in new[] { ".exe", ".dll", ".deps.json", ".runtimeconfig.json" })
            File.Copy(Path.Combine(source, FixtureName + suffix), Path.Combine(destination, FixtureName + suffix));
        return Path.Combine(destination, FixtureName + ".exe");
    }

    private static int AvailablePort()
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var port = Random.Shared.Next(35000, 59000);
            if (GameServerRegistry.PortsAvailable([new("TCP", port, "Synthetic game")], PortProbeMode.ObserveOnly)) return port;
        }
        throw new InvalidOperationException("no free synthetic declared port was available");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
