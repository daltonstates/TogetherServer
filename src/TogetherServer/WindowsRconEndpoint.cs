using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace TogetherServer;

internal static class WindowsRconEndpoint
{
    private const int Ipv4 = 2;
    private const int Ipv6 = 23;
    private const int Listeners = 3;
    private const int AllConnections = 5;
    private const int Listening = 2;
    private const int Established = 5;

    public static void RequirePrivateListener(int port, int processId)
    {
        var listeners = ReadTable(Ipv4, Listeners).Concat(ReadTable(Ipv6, Listeners));
        if (!IsPrivateListener(listeners, port, processId))
            throw new InvalidOperationException("RCON requires an IPv4 loopback-only listener owned by the managed server.");
    }

    public static void RequireManagedConnection(IPEndPoint client, int port, Process process, ManagedRun run)
    {
        RequirePrivateListener(port, process.Id);
        var entries = ReadTable(Ipv4, AllConnections);
        if (!HasManagedConnection(entries, client.Port, port, process.Id) ||
            !WindowsConsoleProcess.MatchesRecordedProcess(process, run.ProcessId, run.StartTimeUtcTicks, run.ExecutablePath))
            throw new InvalidOperationException("The connection could not be verified against the exact managed server.");
    }

    internal static bool IsPrivateListener(IEnumerable<EndpointRow> rows, int port, int processId)
    {
        var relevant = rows.Where(row => row.State == Listening && row.LocalPort == port).ToList();
        return relevant.Any(row => row.LocalAddress.Equals(IPAddress.Loopback)) &&
            relevant.All(row => row.ProcessId == processId && IPAddress.IsLoopback(row.LocalAddress));
    }

    internal static bool HasManagedConnection(IEnumerable<EndpointRow> rows,
        int clientPort, int serverPort, int processId) => rows.Any(row =>
        row.State == Established && row.ProcessId == processId && row.LocalPort == serverPort &&
        row.RemotePort == clientPort && row.LocalAddress.Equals(IPAddress.Loopback) &&
        row.RemoteAddress.Equals(IPAddress.Loopback));

    private static IReadOnlyList<EndpointRow> ReadTable(int family, int tableClass)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("RCON ownership checks require Windows.");
        const int insufficientBuffer = 122;
        var size = 0;
        var result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, tableClass, 0);
        for (var attempt = 0; result == insufficientBuffer && attempt < 3; attempt++)
        {
            if (size is < sizeof(int) or > 16 * 1024 * 1024)
                throw new InvalidDataException("Windows returned an invalid TCP owner table size.");
            var capacity = size;
            var table = Marshal.AllocHGlobal(capacity);
            try
            {
                result = GetExtendedTcpTable(table, ref size, false, family, tableClass, 0);
                if (result != 0) continue;
                if (size < sizeof(int) || size > capacity)
                    throw new InvalidDataException("Windows returned an invalid TCP owner table size.");
                var bytes = new byte[size];
                Marshal.Copy(table, bytes, 0, size);
                return ParseRows(bytes, family == Ipv6);
            }
            finally { Marshal.FreeHGlobal(table); }
        }
        throw new SocketException(unchecked((int)result));
    }

    internal static IReadOnlyList<EndpointRow> ParseRows(ReadOnlySpan<byte> table, bool ipv6)
    {
        if (table.Length < sizeof(int)) throw new InvalidDataException("Windows returned an incomplete TCP owner table.");
        var count = BinaryPrimitives.ReadInt32LittleEndian(table);
        var width = ipv6 ? 56 : 24;
        if (count < 0 || sizeof(int) + (long)width * count > table.Length)
            throw new InvalidDataException("Windows returned an invalid TCP owner table.");
        var rows = new List<EndpointRow>(count);
        for (var index = 0; index < count; index++)
        {
            var row = table.Slice(sizeof(int) + index * width, width);
            rows.Add(ipv6
                ? new(new IPAddress(row[..16]), BinaryPrimitives.ReadUInt16BigEndian(row[20..]),
                    new IPAddress(row.Slice(24, 16)), BinaryPrimitives.ReadUInt16BigEndian(row[44..]),
                    BinaryPrimitives.ReadInt32LittleEndian(row[48..]), BinaryPrimitives.ReadInt32LittleEndian(row[52..]))
                : new(new IPAddress(row.Slice(4, 4)), BinaryPrimitives.ReadUInt16BigEndian(row[8..]),
                    new IPAddress(row.Slice(12, 4)), BinaryPrimitives.ReadUInt16BigEndian(row[16..]),
                    BinaryPrimitives.ReadInt32LittleEndian(row), BinaryPrimitives.ReadInt32LittleEndian(row[20..])));
        }
        return rows;
    }

    internal sealed record EndpointRow(IPAddress LocalAddress, int LocalPort,
        IPAddress RemoteAddress, int RemotePort, int State, int ProcessId);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool order, int family, int tableClass, uint reserved);
}
