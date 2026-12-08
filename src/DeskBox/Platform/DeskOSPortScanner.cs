using System.Runtime.InteropServices;

namespace DeskBox.Platform;

/// <summary>
/// Lists TCP ports that are listening on this PC and the process that owns each one
/// (GetExtendedTcpTable, IPv4 and IPv6), for the DeskOS status bar's dev-server list.
/// </summary>
internal static unsafe class DeskOSPortScanner
{
    private const int AF_INET = 2;
    private const int AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_LISTENER = 3;
    private const uint ERROR_INSUFFICIENT_BUFFER = 122;

    public static List<(int Port, int ProcessId, string Process)> ListListeners()
    {
        var result = new List<(int, int, string)>();
        var names = new Dictionary<int, string>();
        foreach ((int port, int pid) in Read(AF_INET).Concat(Read(AF_INET6)))
        {
            if (pid <= 4)
            {
                continue;
            }

            if (!names.TryGetValue(pid, out string? name))
            {
                name = ProcessImageNameResolver.GetProcessName((uint)pid);
                names[pid] = name;
            }

            if (name.Length > 0)
            {
                result.Add((port, pid, name));
            }
        }

        return result;
    }

    private static List<(int Port, int ProcessId)> Read(int family)
    {
        var rows = new List<(int, int)>();
        uint size = 0;
        uint status = GetExtendedTcpTable(null, ref size, 0, family, TCP_TABLE_OWNER_PID_LISTENER, 0);
        if (status != ERROR_INSUFFICIENT_BUFFER || size == 0)
        {
            return rows;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            byte[] buffer = new byte[size + 1024];
            size = (uint)buffer.Length;
            fixed (byte* p = buffer)
            {
                status = GetExtendedTcpTable(p, ref size, 0, family, TCP_TABLE_OWNER_PID_LISTENER, 0);
                if (status == ERROR_INSUFFICIENT_BUFFER)
                {
                    continue;
                }

                if (status != 0)
                {
                    return rows;
                }

                uint count = *(uint*)p;
                // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, pid (6 x DWORD).
                // MIB_TCP6ROW_OWNER_PID: localAddr[16], localScopeId, localPort, remoteAddr[16], remoteScopeId,
                //                        remotePort, state, pid (56 bytes).
                int rowSize = family == AF_INET ? 24 : 56;
                int portOffset = family == AF_INET ? 8 : 20;
                int pidOffset = family == AF_INET ? 20 : 52;
                byte* row = p + 4;
                for (uint i = 0; i < count; i++, row += rowSize)
                {
                    if ((row - p) + rowSize > size)
                    {
                        break;
                    }

                    uint rawPort = *(uint*)(row + portOffset);
                    int port = (int)(((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF));
                    int pid = (int)*(uint*)(row + pidOffset);
                    rows.Add((port, pid));
                }

                return rows;
            }
        }

        return rows;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetExtendedTcpTable(byte* pTcpTable, ref uint pdwSize, int bOrder, int ulAf, int tableClass, uint reserved);
}
