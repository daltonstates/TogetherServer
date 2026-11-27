using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TogetherServer;

internal static class CustomConsoleCommand
{
    internal const int MaximumCharacters = 1024;
    private const int CommandHeaderBytes = 32;
    private const int MaximumCommandBytes = MaximumCharacters * 4;
    private static readonly TimeSpan DispatchTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ReceiptTimeout = TimeSpan.FromSeconds(4);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool IsValid(string? command)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > MaximumCharacters)
            return false;
        for (var offset = 0; offset < command.Length;)
        {
            if (Rune.DecodeFromUtf16(command.AsSpan(offset), out var rune, out var consumed) != OperationStatus.Done ||
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                    UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
            offset += consumed;
        }
        return true;
    }

    private static string PipeName(Guid operationId) => "TogetherServer.CustomConsole." + operationId.ToString("N");

    internal static async Task SendStdinAsync(Process process, ManagedRun run, string command,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReceiptTimeout);
        using var pipe = new NamedPipeClientStream(".", PipeName(run.OperationId),
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(timeout.Token);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverId) ||
                serverId != run.ConsoleCaptureProcessId ||
                !WindowsConsoleProcess.CaptureIdentityMatches(run) ||
                !WindowsConsoleProcess.MatchesRecordedProcess(process, run.ProcessId, run.StartTimeUtcTicks,
                    run.ExecutablePath))
                throw new InvalidOperationException("The exact managed command pipe could not be verified.");

            var bytes = Utf8.GetBytes(command);
            var data = new byte[CommandHeaderBytes + bytes.Length];
            run.OperationId.TryWriteBytes(data);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), process.Id);
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(20), run.StartTimeUtcTicks!.Value);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(28), bytes.Length);
            bytes.CopyTo(data, CommandHeaderBytes);
            await pipe.WriteAsync(data, timeout.Token);
            var receipt = new byte[1];
            await pipe.ReadExactlyAsync(receipt, timeout.Token);
            if (receipt[0] != 1)
                throw new IOException("The console helper could not confirm command dispatch.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The console helper did not confirm command dispatch in time.");
        }
    }

    internal static async Task ServeStdinAsync(Process process, MinecraftCaptureHandshake identity,
        Guid operationId, CancellationToken stopping)
    {
        var sameUser = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        var input = process.StandardInput.BaseStream;
        while (!stopping.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(PipeName(operationId), PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, sameUser);
            var writingToGame = false;
            try
            {
                await pipe.WaitForConnectionAsync(stopping);
                // A game can exit as soon as it consumes the configured Stop line.
                // Finish acknowledging a dispatched command even if the game exited.
                using var timeout = new CancellationTokenSource(DispatchTimeout);
                var command = await ReadCommandAsync(pipe, identity, operationId, timeout.Token);
                if (command is null || !WindowsConsoleProcess.MatchesRecordedProcess(process, identity.ProcessId,
                        identity.StartTimeUtcTicks, identity.ExecutablePath))
                {
                    await pipe.WriteAsync(new byte[] { 0 }, timeout.Token);
                    continue;
                }

                // Only this helper has the game's stdin handle. A timed-out write can be
                // partial, so the broker stops rather than appending a second command to it.
                timeout.Token.ThrowIfCancellationRequested();
                writingToGame = true;
                var write = WriteGameCommandAsync(input, command, timeout.Token);
                try { await write.WaitAsync(timeout.Token); }
                catch (OperationCanceledException)
                {
                    _ = write.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    throw;
                }
                writingToGame = false;
                await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested || writingToGame)
            {
                return;
            }
            catch (IOException) when (writingToGame)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or DecoderFallbackException)
            {
                // Malformed, abandoned or timed-out requests have no receipt and are never replayed.
            }
        }
    }

    private static async Task WriteGameCommandAsync(Stream input, string command, CancellationToken cancellationToken)
    {
        await input.WriteAsync(Utf8.GetBytes(command + "\r\n"), cancellationToken);
        await input.FlushAsync(cancellationToken);
    }

    private static async Task<string?> ReadCommandAsync(Stream pipe, MinecraftCaptureHandshake identity,
        Guid operationId, CancellationToken cancellationToken)
    {
        var header = new byte[CommandHeaderBytes];
        await pipe.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(28));
        if (new Guid(header.AsSpan(0, 16)) != operationId ||
            BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16)) != identity.ProcessId ||
            BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(20)) != identity.StartTimeUtcTicks ||
            length is < 1 or > MaximumCommandBytes)
            return null;
        var bytes = new byte[length];
        await pipe.ReadExactlyAsync(bytes, cancellationToken);
        var command = Utf8.GetString(bytes);
        return IsValid(command) ? command : null;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
}
