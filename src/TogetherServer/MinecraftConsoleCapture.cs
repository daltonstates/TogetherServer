using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace TogetherServer;

internal sealed record MinecraftCaptureRequest(int Version, Guid OperationId,
    string ExecutablePath, string WorkingDirectory, string LogPath,
    IReadOnlyList<string> Arguments, CustomCaptureOptions? Custom = null);

internal sealed record CustomCaptureOptions(string LogSource, string? LogFile,
    string CommandTransport, int HostProcessId, long HostStartTimeUtcTicks);

internal sealed record MinecraftCaptureHandshake(int Version, int ProcessId,
    long StartTimeUtcTicks, string ExecutablePath);

internal sealed record MinecraftCapturedLine(DateTimeOffset CapturedUtc, string Stream,
    string Message, bool Truncated);

internal static class MinecraftCapturedLogFrame
{
    private const string Prefix = "@TS-MINECRAFT-1";

    public static byte[] Encode(MinecraftCapturedLine line)
    {
        var stream = line.Stream switch
        {
            "Stdout" => "O",
            "Stderr" => "E",
            "File" => "F",
            _ => "C"
        };
        var message = Convert.ToBase64String(Encoding.UTF8.GetBytes(line.Message));
        return Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture,
            $"{Prefix}\t{line.CapturedUtc.UtcTicks}\t{stream}\t{(line.Truncated ? 1 : 0)}\t{message}\n"));
    }

    public static bool TryDecode(ReadOnlySpan<byte> bytes, out MinecraftCapturedLine? line)
    {
        line = null;
        if (bytes.Length > 0 && bytes[^1] == (byte)'\r') bytes = bytes[..^1];
        if (bytes.Length == 0 || bytes.Length > MinecraftConsoleCapture.MaximumFrameBytes) return false;
        var text = Encoding.ASCII.GetString(bytes);
        var fields = text.Split('\t', 5);
        if (fields.Length != 5 || fields[0] != Prefix ||
            !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
            ticks < DateTimeOffset.MinValue.UtcTicks || ticks > DateTimeOffset.MaxValue.UtcTicks ||
            fields[2] is not ("O" or "E" or "F" or "C") || fields[3] is not ("0" or "1"))
            return false;
        try
        {
            var payload = Convert.FromBase64String(fields[4]);
            if (payload.Length > MinecraftConsoleCapture.MaximumCapturedLineBytes) return false;
            line = new(new DateTimeOffset(ticks, TimeSpan.Zero), fields[2] switch
            {
                "O" => "Stdout",
                "E" => "Stderr",
                "F" => "File",
                _ => "Capture"
            }, Encoding.UTF8.GetString(payload), fields[3] == "1");
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

// This internal command is hosted by the same executable as TogetherServer. It
// owns the redirected stdout/stderr pipes for one managed process so capture
// continues across a Host restart. The built-in games keep their console stdin
// and fixed action path. Custom can opt into a separate single-line stdin broker.
internal static class MinecraftConsoleCapture
{
    internal const string Command = "--internal-minecraft-console-capture";
    internal const string CustomCommand = "--internal-custom-console-capture";
    internal const string NoGameFailurePrefix = "ERROR:NO_GAME:";
    private const int MaximumCapturedLineCharacters = 4 * 1024;
    internal const int MaximumCapturedLineBytes = 16 * 1024;
    internal const int MaximumFrameBytes = 32 * 1024;
    private const int CaptureQueueCapacity = 512;
    private const long MaximumLogBytes = 8L * 1024 * 1024;
    private const int MaximumRequestBytes = 64 * 1024;
    private const int MaximumCustomRequestBytes = 256 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static bool IsCommand(string[] args) =>
        args.Length == 3 && args[0] is Command or CustomCommand;

    internal static async Task<int> RunAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows() || !IsCommand(args)) return 2;
        var customLaunch = args[0] == CustomCommand;
        using var handshake = new NamedPipeClientStream(".", args[2],
            customLaunch ? PipeDirection.InOut : PipeDirection.Out,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await handshake.ConnectAsync(timeout.Token);
            if (customLaunch)
            {
                var approved = new byte[1];
                await handshake.ReadExactlyAsync(approved, timeout.Token);
                if (approved[0] != 1) return 4;
            }
        }
        catch
        {
            return 4;
        }

        MinecraftCaptureRequest request;
        CustomConsoleFileSource? fileSource = null;
        try
        {
            request = ReadAndValidateRequest(args[1], customLaunch);
            if (request.Custom is { } custom)
            {
                VerifyCustomLaunchHost(handshake, custom);
                if (custom.LogSource == "File")
                {
                    fileSource = new CustomConsoleFileSource(request.WorkingDirectory, custom.LogFile, request.LogPath);
                    fileSource.Checkpoint();
                }
            }
        }
        catch (Exception ex)
        {
            TryWriteNoGameFailure(handshake, ex);
            return 3;
        }
        TryDelete(args[1]);

        var queue = Channel.CreateBounded<MinecraftCapturedLine>(new BoundedChannelOptions(CaptureQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        var drops = new CaptureDropCounter();
        var sink = request.Custom?.LogSource == "None"
            ? Task.CompletedTask
            : DrainLogAsync(request.LogPath, queue.Reader, drops, request.Custom is not null);
        using var stopping = new CancellationTokenSource();
        using var draining = new CancellationTokenSource();
        var launchAttempted = false;
        Process? process = null;
        try
        {
            var redirectInput = request.Custom?.CommandTransport == "Stdin";
            var start = new ProcessStartInfo(request.ExecutablePath)
            {
                UseShellExecute = false,
                WorkingDirectory = request.WorkingDirectory,
                CreateNoWindow = false,
                RedirectStandardInput = redirectInput,
                StandardInputEncoding = redirectInput ? new UTF8Encoding(false) : null,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in request.Arguments) start.ArgumentList.Add(argument);
            launchAttempted = true;
            process = Process.Start(start) ?? throw new InvalidOperationException("The managed game process did not start.");
            var showPipes = request.Custom?.LogSource is null or "Console";
            var standardOutput = showPipes
                ? DrainStreamAsync(process.StandardOutput.BaseStream, "Stdout", queue.Writer, drops, draining.Token)
                : DiscardStreamAsync(process.StandardOutput.BaseStream, draining.Token);
            var standardError = showPipes
                ? DrainStreamAsync(process.StandardError.BaseStream, "Stderr", queue.Writer, drops, draining.Token)
                : DiscardStreamAsync(process.StandardError.BaseStream, draining.Token);

            var started = new MinecraftCaptureHandshake(request.Version, process.Id,
                process.StartTime.ToUniversalTime().Ticks,
                request.ExecutablePath);
            var input = redirectInput
                ? ObserveStdinBrokerAsync(process, started, request.OperationId, queue.Writer, drops, stopping.Token)
                : Task.CompletedTask;
            var followFile = fileSource is null
                ? Task.CompletedTask
                : DrainFileAsync(fileSource, queue.Writer, drops, stopping.Token);
            var handshakeBytes = JsonSerializer.SerializeToUtf8Bytes(started, Json);
            try
            {
                handshake.Write(handshakeBytes);
                handshake.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Keep draining the exact game process even if the launch
                // acknowledgement cannot reach the main Host process.
            }
            finally { handshake.Dispose(); }

            await process.WaitForExitAsync();
            stopping.Cancel();
            if (request.Custom is not null)
                draining.CancelAfter(TimeSpan.FromSeconds(2));
            var channels = Task.WhenAll(standardOutput, standardError, input, followFile);
            if (request.Custom is null)
                await channels;
            else
                await FinishCustomDrainsAsync(channels, queue.Writer, drops);
            queue.Writer.TryComplete();
            await sink;
            return process.ExitCode;
        }
        catch (Exception ex)
        {
            if (process is null && (!launchAttempted || request.Custom is null))
                TryWriteNoGameFailure(handshake, ex);
            stopping.Cancel();
            draining.Cancel();
            TryQueue(queue.Writer, drops, new(DateTimeOffset.UtcNow, "Capture",
                "Console capture became unavailable; lifecycle authority is unchanged (" +
                ex.GetType().Name + ").", false));
            queue.Writer.TryComplete();
            try { await sink; }
            catch { }
            return 5;
        }
        finally
        {
            process?.Dispose();
        }
    }

    internal static MinecraftCaptureRequest CreateRequest(ManagedRun run,
        IReadOnlyList<string> arguments) => new(1, run.OperationId, run.ExecutablePath,
        run.WorldDirectory, run.LogPath, arguments);

    internal static MinecraftCaptureRequest CreateCustomRequest(ManagedRun run,
        IReadOnlyList<string> arguments)
    {
        var custom = run.CustomExecutable ??
            throw new InvalidOperationException("The Custom launch requires a saved executable definition.");
        using var host = Process.GetCurrentProcess();
        return new(2, run.OperationId, run.ExecutablePath, custom.WorkingDirectory, run.LogPath, arguments,
            new(custom.Template.LogSource, custom.Template.LogFile, custom.Template.CommandTransport,
                host.Id, host.StartTime.ToUniversalTime().Ticks));
    }

    internal static void WriteRequest(string path, MinecraftCaptureRequest request)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(request, Json);
        if (payload.Length > (request.Custom is null ? MaximumRequestBytes : MaximumCustomRequestBytes))
            throw new InvalidOperationException("The managed console capture request is too large.");
        if (request.Custom is not null) CustomConsoleFileSource.RequireUnlinkedDirectories(path);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            4096, FileOptions.WriteThrough);
        if (request.Custom is not null) CustomConsoleFileSource.VerifyRegularFile(stream.SafeFileHandle, path);
        stream.Write(payload);
        stream.Flush(true);
    }

    internal static MinecraftCaptureHandshake ParseHandshake(ReadOnlySpan<byte> payload, int expectedVersion = 1)
    {
        if (payload.Length is 0 or > 4096)
            throw new InvalidDataException("Minecraft capture handshake is invalid.");
        var result = JsonSerializer.Deserialize<MinecraftCaptureHandshake>(payload, Json);
        if (result is null || result.Version != expectedVersion || result.ProcessId <= 0 ||
            result.StartTimeUtcTicks <= 0 || string.IsNullOrWhiteSpace(result.ExecutablePath))
            throw new InvalidDataException("Minecraft capture handshake is invalid.");
        return result;
    }

    private static MinecraftCaptureRequest ReadAndValidateRequest(string requestPath, bool customLaunch)
    {
        if (customLaunch && !CustomExecutableServer.IsLocalPath(requestPath))
            throw new InvalidDataException("The Custom console launch request path must be local.");
        var fullRequestPath = Path.GetFullPath(requestPath);
        var info = new FileInfo(fullRequestPath);
        if (!info.Exists || info.Length is <= 0 or > MaximumCustomRequestBytes ||
            (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Minecraft capture request is unavailable.");
        var directory = info.Directory ?? throw new InvalidDataException("Minecraft capture directory is missing.");
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Minecraft capture directory cannot be a filesystem link.");
        if (customLaunch) CustomConsoleFileSource.RequireUnlinkedDirectories(fullRequestPath);
        using var input = new FileStream(fullRequestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (customLaunch) CustomConsoleFileSource.VerifyRegularFile(input.SafeFileHandle, fullRequestPath);
        if (input.Length is <= 0 or > MaximumCustomRequestBytes)
            throw new InvalidDataException("The managed console capture request is too large.");
        var payload = new byte[(int)input.Length];
        input.ReadExactly(payload);
        var request = JsonSerializer.Deserialize<MinecraftCaptureRequest>(payload, Json)
            ?? throw new InvalidDataException("Minecraft capture request is invalid.");
        if (request.Version is not (1 or 2) || (request.Version == 2) != (request.Custom is not null) ||
            customLaunch != (request.Custom is not null) ||
            request.OperationId == Guid.Empty || request.Arguments is null ||
            !info.Name.Equals(request.OperationId.ToString("N") + ".capture.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Minecraft capture request identity is invalid.");

        var logPath = Path.GetFullPath(request.LogPath);
        var expectedLog = Path.Combine(directory.FullName, request.OperationId.ToString("N") + ".log");
        if (!logPath.Equals(expectedLog, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Minecraft capture log is not the owned operation log.");
        var executable = Path.GetFullPath(request.ExecutablePath);
        var workingDirectory = Path.GetFullPath(request.WorkingDirectory);
        if (request.Custom is { } custom)
        {
            if (!directory.Name.Equals("logs", StringComparison.OrdinalIgnoreCase) ||
                !CustomExecutableServer.IsLocalPath(request.ExecutablePath) ||
                !CustomExecutableServer.IsLocalPath(request.WorkingDirectory) ||
                !CustomExecutableServer.IsLocalPath(request.LogPath) ||
                !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                CustomExecutableServer.IsScriptHost(executable) ||
                request.Arguments.Count > 32 ||
                request.Arguments.Any(arg => arg is null || arg.Length > 8192 || arg.Any(char.IsControl)) ||
                request.Arguments.Sum(arg => arg.Length + 1) > 16384 ||
                custom.LogSource is not ("Console" or "File" or "None") ||
                (custom.LogSource == "File") != (custom.LogFile is not null) ||
                custom.CommandTransport is not ("Stdin" or "WindowsConsole" or "Rcon" or "None"))
                throw new InvalidDataException("The Custom console launch request is invalid.");
            if (!ManagedImportFiles.PlainFile(executable) || !Directory.Exists(workingDirectory))
                throw new InvalidDataException("The selected Custom executable or working directory is unavailable.");
            return request with
            {
                ExecutablePath = executable,
                WorkingDirectory = workingDirectory,
                LogPath = logPath,
                Arguments = request.Arguments.ToArray()
            };
        }

        if (payload.Length > MaximumRequestBytes)
            throw new InvalidDataException("Minecraft capture request is too large.");
        if (!File.Exists(executable) || !Directory.Exists(workingDirectory))
            throw new InvalidDataException("Minecraft capture target is missing.");
        var name = Path.GetFileName(executable);
        if (name.Equals("java.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (request.Arguments.Count != 3 || request.Arguments[0] != "-jar" ||
                request.Arguments[2] != "nogui" || !Path.IsPathFullyQualified(request.Arguments[1]) ||
                !File.Exists(request.Arguments[1]) ||
                !Path.GetDirectoryName(Path.GetFullPath(request.Arguments[1]))!
                    .Equals(workingDirectory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Minecraft Java capture arguments are invalid.");
        }
        else if (name.Equals("TerrariaServer.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!ValidTerrariaArguments(workingDirectory, request.Arguments) ||
                !File.Exists(request.Arguments[1]) ||
                request.Arguments.Count == 7 && !File.Exists(request.Arguments[6]))
                throw new InvalidDataException("Terraria capture arguments are invalid.");
        }
        else if (!name.Equals("bedrock_server.exe", StringComparison.OrdinalIgnoreCase) ||
                 request.Arguments.Count != 0)
        {
            throw new InvalidDataException("Console capture supports only fixed Java, Bedrock, or Terraria launches.");
        }
        return request with
        {
            ExecutablePath = executable,
            WorkingDirectory = workingDirectory,
            LogPath = logPath,
            Arguments = request.Arguments.ToArray()
        };
    }

    private static void VerifyCustomLaunchHost(NamedPipeClientStream handshake, CustomCaptureOptions custom)
    {
        if (custom.HostProcessId <= 0 || custom.HostProcessId == Environment.ProcessId ||
            !CustomConsoleCommand.GetNamedPipeServerProcessId(handshake.SafePipeHandle, out var serverId) ||
            serverId != (uint)custom.HostProcessId)
            throw new InvalidDataException("The Custom console launch host could not be verified.");
        using var host = Process.GetProcessById(custom.HostProcessId);
        if (!WindowsConsoleProcess.MatchesRecordedProcess(host, custom.HostProcessId,
                custom.HostStartTimeUtcTicks, Environment.ProcessPath))
            throw new InvalidDataException("The Custom console launch host identity changed.");
    }

    internal static bool ValidTerrariaArguments(string workingDirectory, IReadOnlyList<string> arguments)
    {
        if (!Path.IsPathFullyQualified(workingDirectory) || arguments.Count is not (5 or 7) ||
            arguments[0] != "-world" || arguments[2] != "-port" || arguments[4] != "-noupnp" ||
            !int.TryParse(arguments[3], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535 || !Path.IsPathFullyQualified(arguments[1]) ||
            !Path.GetExtension(arguments[1]).Equals(".wld", StringComparison.OrdinalIgnoreCase) ||
            !ValheimSetup.ValidWorldId(Path.GetFileNameWithoutExtension(arguments[1])) ||
            !Path.GetDirectoryName(Path.GetFullPath(arguments[1]))!.Equals(Path.GetFullPath(workingDirectory), StringComparison.OrdinalIgnoreCase))
            return false;
        return arguments.Count == 5 || arguments[5] == "-config" &&
            Path.IsPathFullyQualified(arguments[6]) &&
            Path.GetFullPath(arguments[6]).Equals(Path.Combine(Path.GetFullPath(workingDirectory), "serverconfig.txt"), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task DrainStreamAsync(Stream input, string stream,
        ChannelWriter<MinecraftCapturedLine> output, CaptureDropCounter drops,
        CancellationToken cancellationToken)
    {
        var bytes = new byte[8192];
        var lines = new CaptureLines(stream, output, drops);
        try
        {
            while (true)
            {
                var read = await input.ReadAsync(bytes, cancellationToken);
                if (read == 0) break;
                lines.Append(bytes.AsMemory(0, read));
            }
            lines.Complete();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            TryQueue(output, drops, new(DateTimeOffset.UtcNow, "Capture",
                stream + " capture ended unexpectedly; lifecycle authority is unchanged.", false));
        }
    }

    private static async Task DiscardStreamAsync(Stream input, CancellationToken cancellationToken)
    {
        try { await input.CopyToAsync(Stream.Null, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    private static async Task DrainFileAsync(CustomConsoleFileSource source,
        ChannelWriter<MinecraftCapturedLine> output, CaptureDropCounter drops, CancellationToken stopping)
    {
        var lines = new CaptureLines("File", output, drops);
        await source.FollowAsync(lines.Append, () =>
        {
            lines.Reset();
            TryQueue(output, drops, new(DateTimeOffset.UtcNow, "Capture",
                "The server log was rotated or truncated.", false));
        }, () => TryQueue(output, drops, new(DateTimeOffset.UtcNow, "Capture",
            "The configured server log could not be read safely.", false)), stopping);
        lines.Complete();
    }

    private static async Task ObserveStdinBrokerAsync(Process process, MinecraftCaptureHandshake identity,
        Guid operationId, ChannelWriter<MinecraftCapturedLine> output, CaptureDropCounter drops,
        CancellationToken stopping)
    {
        try { await CustomConsoleCommand.ServeStdinAsync(process, identity, operationId, stopping); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   InvalidOperationException or Win32Exception)
        {
            TryQueue(output, drops, new(DateTimeOffset.UtcNow, "Capture",
                "The Custom stdin command channel became unavailable.", false));
        }
    }

    private static async Task FinishCustomDrainsAsync(Task channels,
        ChannelWriter<MinecraftCapturedLine> output, CaptureDropCounter drops)
    {
        try { await channels.WaitAsync(TimeSpan.FromSeconds(4)); }
        catch (TimeoutException)
        {
            // A descendant can inherit the redirected handles. Waiting for their
            // EOF would keep the capture host alive indefinitely after the game exits.
            _ = channels.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            TryQueue(output, drops, new(DateTimeOffset.UtcNow, "Capture",
                "The output channels did not close after the managed process exited.", true));
        }
    }

    private static void TryQueue(ChannelWriter<MinecraftCapturedLine> output,
        CaptureDropCounter drops, MinecraftCapturedLine line)
    {
        if (!output.TryWrite(line)) Interlocked.Increment(ref drops.Count);
    }

    private static async Task DrainLogAsync(string path, ChannelReader<MinecraftCapturedLine> input,
        CaptureDropCounter drops, bool custom)
    {
        FileStream? stream = null;
        var capped = false;
        try
        {
            stream = custom ? CustomConsoleFileSource.OpenOwnedOutput(path) :
                new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            stream.Seek(0, SeekOrigin.End);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or
                                   Win32Exception or InvalidDataException)
        {
            // Keep consuming and discarding. A display-log failure must never
            // backpressure or become authority over the managed game process.
            stream?.Dispose();
            stream = null;
        }

        try
        {
            var pendingFlush = 0;
            await foreach (var line in input.ReadAllAsync())
            {
                var dropped = Interlocked.Exchange(ref drops.Count, 0);
                if (dropped > 0)
                {
                    await WriteFrame(new(DateTimeOffset.UtcNow, "Capture",
                        $"{dropped} console lines were dropped while the bounded capture queue was full.", true));
                    pendingFlush++;
                }
                await WriteFrame(line);
                pendingFlush++;
                if (stream is not null && (pendingFlush >= 64 || !input.TryPeek(out _)))
                {
                    await stream.FlushAsync();
                    pendingFlush = 0;
                }
            }
            var finalDropped = Interlocked.Exchange(ref drops.Count, 0);
            if (finalDropped > 0)
                await WriteFrame(new(DateTimeOffset.UtcNow, "Capture",
                    $"{finalDropped} console lines were dropped while the bounded capture queue was full.", true));
            if (stream is not null) await stream.FlushAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // The reader tasks have already drained the process pipes into a
            // bounded channel. A failed file sink is intentionally nonfatal.
        }
        finally
        {
            if (stream is not null) await stream.DisposeAsync();
        }

        async Task WriteFrame(MinecraftCapturedLine line)
        {
            if (stream is null || capped) return;
            var frame = MinecraftCapturedLogFrame.Encode(line);
            var marker = MinecraftCapturedLogFrame.Encode(new(DateTimeOffset.UtcNow, "Capture",
                "Console capture reached its bounded 8 MiB limit. Later output was drained but not retained.", true));
            if (stream.Position + frame.Length + marker.Length <= MaximumLogBytes)
            {
                await stream.WriteAsync(frame);
                return;
            }
            if (stream.Position + marker.Length <= MaximumLogBytes) await stream.WriteAsync(marker);
            capped = true;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryWriteNoGameFailure(Stream handshake, Exception failure)
    {
        var payload = Encoding.UTF8.GetBytes(NoGameFailurePrefix + failure.GetType().Name);
        try
        {
            handshake.Write(payload);
            handshake.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    private sealed class CaptureDropCounter
    {
        public int Count;
    }

    private sealed class CaptureLines(string source, ChannelWriter<MinecraftCapturedLine> output,
        CaptureDropCounter drops)
    {
        private readonly Decoder decoder = new UTF8Encoding(false, false).GetDecoder();
        private readonly char[] characters = new char[8192];
        private readonly StringBuilder line = new(512);
        private bool truncated;

        internal void Append(ReadOnlyMemory<byte> data)
        {
            var remaining = data.Span;
            while (!remaining.IsEmpty)
            {
                decoder.Convert(remaining, characters, false, out var bytesUsed, out var charsUsed, out _);
                Consume(characters.AsSpan(0, charsUsed));
                remaining = remaining[bytesUsed..];
            }
        }

        internal void Complete()
        {
            decoder.Convert(ReadOnlySpan<byte>.Empty, characters, true, out _, out var charsUsed, out _);
            Consume(characters.AsSpan(0, charsUsed));
            if (line.Length > 0 || truncated) Emit();
        }

        internal void Reset()
        {
            decoder.Reset();
            line.Clear();
            truncated = false;
        }

        private void Consume(ReadOnlySpan<char> decoded)
        {
            foreach (var character in decoded)
            {
                if (character == '\n')
                {
                    if (line.Length > 0 && line[^1] == '\r') line.Length--;
                    Emit();
                    line.Clear();
                    truncated = false;
                }
                else if (line.Length < MaximumCapturedLineCharacters)
                {
                    line.Append(character);
                }
                else
                {
                    truncated = true;
                }
            }
        }

        private void Emit() =>
            TryQueue(output, drops, new(DateTimeOffset.UtcNow, source, line.ToString(), truncated));
    }
}
