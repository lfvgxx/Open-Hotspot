// Clientes del hotspot a partir de la tabla de vecinos IPv4 (ARP) de
// Windows, vía P/Invoke GetIpNetTable2 (iphlpapi.dll, MIB_IPNET_TABLE2).
// Se filtra a la subred /24 de ICS (ScopeAddress) excluyendo la propia
// dirección del hotspot, broadcast/multicast y entradas incompletas o
// permanentes de broadcast. Se mantiene first/last seen entre llamadas.
// Name queda null en el MVP salvo que una petición Wi-Fi Direct identifique
// a un cliente ya conocido por su MAC.

using System.Net;
using System.Runtime.InteropServices;

namespace OpenHotspot.Core;

internal sealed class ClientTracker
{
    private readonly object _gate = new();
    private readonly Dictionary<string, HotspotClient> _clients =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Foto actual de clientes conocidos, por orden de primera vez.</summary>
    public IReadOnlyList<HotspotClient> Snapshot()
    {
        lock (_gate)
        {
            return _clients.Values
                .OrderBy(c => c.FirstSeen)
                .ToList();
        }
    }

    public void Clear()
    {
        lock (_gate)
            _clients.Clear();
    }

    /// <summary>
    /// Relee la tabla ARP, actualiza first/last seen y devuelve los clientes
    /// vistos por primera vez en esta pasada (para disparar ClientSeen).
    /// Si el P/Invoke falla, registra y devuelve vacío: se conserva lo
    /// conocido.
    /// </summary>
    public IReadOnlyList<HotspotClient> Refresh(IPAddress scopeAddress, HotspotLogger log)
    {
        List<(string Mac, string Ip)> entries;
        try
        {
            entries = ReadArpTable(scopeAddress);
        }
        catch (Exception ex)
        {
            log.Error("No se pudo leer la tabla ARP de clientes; se devuelve lo conocido.", ex);
            return Array.Empty<HotspotClient>();
        }

        var newClients = new List<HotspotClient>();
        DateTimeOffset now = DateTimeOffset.Now;

        lock (_gate)
        {
            foreach ((string mac, string ip) in entries)
            {
                if (_clients.TryGetValue(mac, out HotspotClient? existing))
                {
                    _clients[mac] = existing with { IpAddress = ip, LastSeen = now };
                }
                else
                {
                    var client = new HotspotClient(
                        MacAddress: mac,
                        IpAddress: ip,
                        Name: null,
                        FirstSeen: now,
                        LastSeen: now);
                    _clients[mac] = client;
                    newClients.Add(client);
                }
            }
        }

        foreach (HotspotClient client in newClients)
            log.Info($"Cliente nuevo en el hotspot: {client.MacAddress} ({client.IpAddress}).");

        return newClients;
    }

    /// <summary>
    /// Pone nombre a un cliente ya conocido (petición Wi-Fi Direct con MAC
    /// identificable). No crea clientes nuevos: una petición Wi-Fi Direct
    /// no garantiza que el dispositivo llegara a unirse por la clave WPA2.
    /// </summary>
    public void NoteName(string macAddress, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;

        lock (_gate)
        {
            if (_clients.TryGetValue(macAddress, out HotspotClient? existing)
                && string.IsNullOrWhiteSpace(existing.Name))
            {
                _clients[macAddress] = existing with { Name = name };
            }
        }
    }

    // ---- Tabla ARP vía GetIpNetTable2 ----

    private const ushort AfInet = 2;

    // NL_NEIGHBOR_STATE
    private const int NeighborUnreachable = 0;
    private const int NeighborIncomplete = 1;
    // NeighborPermanent = 6: ver el filtro de broadcast más abajo.

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIpNetTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeMibTable(IntPtr memory);

    /// <summary>
    /// MIB_IPNET_ROW2 con layout explícito (x64). Solo se declaran los
    /// campos que se leen; el tamaño total (88 bytes) y los offsets son los
    /// de la estructura nativa:
    ///   0   SOCKADDR_INET Address (28 bytes; familia en 0, IPv4 en 4)
    ///   32  NET_LUID InterfaceLuid (tras InterfaceIndex en 28)
    ///   40  UCHAR PhysicalAddress[32]
    ///   72  ULONG PhysicalAddressLength
    ///   76  NL_NEIGHBOR_STATE State
    ///   80  Flags, 84 ULONG ReachabilityTime
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 88)]
    private struct MibIpNetRow2
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(4)] public byte Ip0;
        [FieldOffset(5)] public byte Ip1;
        [FieldOffset(6)] public byte Ip2;
        [FieldOffset(7)] public byte Ip3;
        [FieldOffset(40)] public byte Mac0;
        [FieldOffset(41)] public byte Mac1;
        [FieldOffset(42)] public byte Mac2;
        [FieldOffset(43)] public byte Mac3;
        [FieldOffset(44)] public byte Mac4;
        [FieldOffset(45)] public byte Mac5;
        [FieldOffset(72)] public uint PhysicalAddressLength;
        [FieldOffset(76)] public int State;
    }

    private static List<(string Mac, string Ip)> ReadArpTable(IPAddress scopeAddress)
    {
        var result = new List<(string, string)>();
        byte[] scope = scopeAddress.GetAddressBytes();

        uint error = GetIpNetTable2(AfInet, out IntPtr table);
        if (error != 0)
        {
            throw new InvalidOperationException(
                $"GetIpNetTable2 falló con código {error}.");
        }

        try
        {
            // MIB_IPNET_TABLE2: ULONG NumEntries + relleno de alineación,
            // las filas empiezan en el offset 8.
            int count = Marshal.ReadInt32(table);
            int rowSize = Marshal.SizeOf<MibIpNetRow2>();
            IntPtr rows = table + 8;

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibIpNetRow2>(rows + i * rowSize);

                if (row.Family != AfInet)
                    continue;

                // Solo la subred /24 de ICS, sin la propia dirección del
                // hotspot, ni la dirección de red ni broadcast.
                if (row.Ip0 != scope[0] || row.Ip1 != scope[1] || row.Ip2 != scope[2])
                    continue;
                if (row.Ip3 == scope[3] || row.Ip3 == 0 || row.Ip3 == 255)
                    continue;

                // Entradas incompletas/inaccesibles: aún no hay cliente ahí.
                if (row.State is NeighborIncomplete or NeighborUnreachable)
                    continue;

                if (row.PhysicalAddressLength != 6)
                    continue;

                byte[] mac = { row.Mac0, row.Mac1, row.Mac2, row.Mac3, row.Mac4, row.Mac5 };

                bool allZero = mac.All(b => b == 0);
                bool broadcast = mac.All(b => b == 0xFF);
                bool multicast = (mac[0] & 0x01) != 0;
                if (allZero || broadcast || multicast)
                    continue;

                // Las permanentes de broadcast ya quedaron fuera arriba;
                // una permanente normal (raro) sí puede ser un cliente real.
                string macText = string.Join(":", mac.Select(b => b.ToString("X2")));
                string ipText = $"{row.Ip0}.{row.Ip1}.{row.Ip2}.{row.Ip3}";
                result.Add((macText, ipText));
            }
        }
        finally
        {
            FreeMibTable(table);
        }

        return result;
    }
}
