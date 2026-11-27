using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

// Native acceptance only. The nonce-marked working directory is the sole file
// target. Only the explicit RCON case opens a listener, on IPv4 loopback.
internal static class CustomTemplateFixture
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length is < 4 or > 5 || args[1] != "Synthetic World With Spaces" ||
            !Guid.TryParseExact(args[2], "N", out var identifier) || identifier == Guid.Empty)
            return 2;

        var nonce = args[2];
        var marker = new FileInfo(".synthetic-custom-template");
        if (!marker.Exists || marker.Length != nonce.Length ||
            (marker.Attributes & FileAttributes.ReparsePoint) != 0 || File.ReadAllText(marker.FullName) != nonce)
            return 3;

        var mode = args[3];
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        if (mode == "rcon")
        {
            if (args.Length != 5 || !int.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
                port is < 1024 or > 65535)
                return 2;
            return await RunRconAsync(port, nonce, lifetime.Token);
        }
        if (args.Length != 4 || mode is not ("console" or "file" or "windows-console")) return 2;
        if (Console.IsInputRedirected != (mode != "windows-console"))
        {
            Console.Error.WriteLine("synthetic console input transport did not match the fixture mode");
            return 2;
        }

        using var fileOutput = mode == "file" ? new StreamWriter(new FileStream(
            Path.Combine("logs", "fixture.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true } : null;
        var output = (TextWriter?)fileOutput ?? Console.Out;
        Console.Error.WriteLine("synthetic stderr startup");
        output.WriteLine("synthetic startup " + mode);
        try
        {
            while (await ReadCommandAsync(mode, lifetime.Token) is { } command)
            {
                switch (command)
                {
                    case "fixture first":
                        output.WriteLine("synthetic echo first");
                        break;
                    case "fixture later":
                        output.WriteLine("synthetic echo later");
                        break;
                    case "fixture stale":
                        output.WriteLine("synthetic unexpected stale command");
                        break;
                    case "fixture overlong":
                        output.WriteLine("synthetic oversized line " + string.Concat(Enumerable.Repeat("payload content ", 3000)));
                        break;
                    case "fixture stop":
                        output.WriteLine("synthetic graceful exit");
                        WriteStopReceipt(mode, nonce);
                        return 0;
                    default:
                        output.WriteLine("synthetic unrecognized command");
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        return 4;
    }

    private static async Task<string?> ReadCommandAsync(string mode, CancellationToken cancellationToken)
    {
        if (mode != "windows-console") return await Console.In.ReadLineAsync(cancellationToken);

        // A classic console read can block a thread. The fixture's deadline
        // still needs to expire if native input dispatch fails.
        return await Task.Run(Console.ReadLine).WaitAsync(cancellationToken);
    }

    private static async Task<int> RunRconAsync(int port, string nonce, CancellationToken lifetime)
    {
        var configuration = new FileInfo(".synthetic-rcon-password");
        if (!configuration.Exists || configuration.Length != 32 ||
            (configuration.Attributes & FileAttributes.ReparsePoint) != 0)
            return 3;
        var password = File.ReadAllText(configuration.FullName);
        if (password.Length != 32 || !password.All(char.IsAsciiHexDigit)) return 3;

        var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try
        {
            listener.Start(backlog: 1);
            Console.WriteLine("synthetic startup rcon");
            while (!lifetime.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(lifetime);
                using var stream = client.GetStream();
                using var exchange = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                exchange.CancelAfter(TimeSpan.FromSeconds(5));
                var cancellationToken = exchange.Token;
                var stopRequested = false;
                try
                {
                    var auth = await ReadPacketAsync(stream, cancellationToken);
                    if (auth.Type != 3 || !string.Equals(auth.Body, password, StringComparison.Ordinal))
                    {
                        await WritePacketAsync(stream, -1, 2, "", cancellationToken);
                        Console.WriteLine("synthetic RCON denied authentication");
                        continue;
                    }
                    await WritePacketAsync(stream, auth.Id, 0, "", cancellationToken);
                    await WritePacketAsync(stream, auth.Id, 2, "", cancellationToken);

                    var command = await ReadPacketAsync(stream, cancellationToken);
                    if (command.Type != 2) continue;
                    switch (command.Body)
                    {
                        case "fixture rcon":
                            // The synthetic reply deliberately includes the synthetic
                            // credential to exercise Host response redaction.
                            await WritePacketAsync(stream, command.Id, 0, "synthetic RCON reply " + password, cancellationToken);
                            Console.WriteLine("synthetic RCON command received");
                            break;
                        case "fixture stop":
                            stopRequested = true;
                            await WritePacketAsync(stream, command.Id, 0, "synthetic graceful exit", cancellationToken);
                            break;
                        default:
                            await WritePacketAsync(stream, command.Id, 0, "synthetic unsupported command", cancellationToken);
                            break;
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
                {
                    // A closed or incomplete test connection must not expose its payload.
                }
                if (!stopRequested) continue;
                WriteStopReceipt("rcon", nonce);
                return 0;
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (SocketException)
        {
            Console.Error.WriteLine("synthetic RCON loopback listener failed");
            return 5;
        }
        finally { listener.Stop(); }
        return 4;
    }

    private static async ValueTask<RconPacket> ReadPacketAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 10 or > 2048) throw new InvalidDataException("Synthetic RCON frame length is invalid.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        if (payload[^1] != 0 || payload[^2] != 0 || payload.AsSpan(8, length - 10).Contains((byte)0))
            throw new InvalidDataException("Synthetic RCON frame terminators are invalid.");
        return new(BinaryPrimitives.ReadInt32LittleEndian(payload), BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4)),
            Encoding.UTF8.GetString(payload, 8, length - 10));
    }

    private static ValueTask WritePacketAsync(Stream stream, int id, int type, string message, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(message);
        var packet = new byte[14 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, 10 + body.Length);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), id);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), type);
        body.CopyTo(packet.AsSpan(12));
        return stream.WriteAsync(packet.AsMemory(), cancellationToken);
    }

    private static void WriteStopReceipt(string mode, string nonce)
    {
        using var receipt = new StreamWriter(new FileStream($"{mode}.stopped", FileMode.CreateNew, FileAccess.Write));
        receipt.Write(nonce);
    }

    private readonly record struct RconPacket(int Id, int Type, string Body);
}
