// Contrato IOCTL entre ohfilterctl (modo usuario) y ohfilter.sys
// (driver NDIS lightweight filter, fase 3 v0 pass-through).
//
// Espejo exacto de driver/ohfilter/ohfilter_ioctl.h: si cambia la
// cabecera, cambia este archivo (y sube OHFILTER_PROTOCOL_VERSION si
// el cambio es incompatible). Las constantes y desplazamientos de
// abajo salen de esa cabecera, incluidas sus aserciones de tamaño.
//
// Dispositivo de control: \\.\OpenHotspotFilter (enlace simbólico que
// crea el driver; su ACL decide quién puede abrirlo: administradores
// y SYSTEM).
//
// Los tres IOCTL son METHOD_BUFFERED con estructuras de tamaño fijo,
// little-endian, alineación natural Pack=8. Toda petición lleva la
// misma entrada OHFILTER_REQUEST { Size = 8, Version = 1 } y el
// driver rechaza cualquier tamaño o versión distintos del exacto:
//
//   OHFILTER_IOCTL_GET_VERSION
//     = CTL_CODE(FILE_DEVICE_NETWORK=0x12, 0x800, METHOD_BUFFERED,
//                FILE_READ_ACCESS) = 0x00126000
//     Entrada: OHFILTER_REQUEST (8 bytes).
//     Salida : OHFILTER_VERSION_INFO (24 bytes).
//
//   OHFILTER_IOCTL_GET_COUNTERS
//     = CTL_CODE(0x12, 0x801, METHOD_BUFFERED, FILE_READ_ACCESS)
//     = 0x00126004
//     Entrada: OHFILTER_REQUEST (8 bytes).
//     Salida : OHFILTER_COUNTERS (10520 bytes, tamaño exacto exigido).
//
//   OHFILTER_IOCTL_RESET_COUNTERS
//     = CTL_CODE(0x12, 0x802, METHOD_BUFFERED, FILE_WRITE_ACCESS)
//     = 0x0012A008
//     Entrada: OHFILTER_REQUEST (8 bytes). Salida: ninguna.
//     Pone a cero los contadores de TODOS los adaptadores (v0 no
//     tiene reset por adaptador).
//
// OHFILTER_VERSION_INFO (24 bytes):
//   +0  UINT32 Size          sizeof de la estructura
//   +4  UINT32 Version       OHFILTER_PROTOCOL_VERSION (= 1)
//   +8  UINT32 DriverMajor
//   +12 UINT32 DriverMinor
//   +16 UINT32 MaxAdapters   OHFILTER_MAX_ADAPTERS (= 32)
//   +20 UINT32 Reserved      0
//
// OHFILTER_COUNTERS (10520 bytes):
//   +0  UINT32 Size          sizeof(OHFILTER_COUNTERS)
//   +4  UINT32 Version       OHFILTER_PROTOCOL_VERSION
//   +8  UINT32 AdapterCount  entradas válidas en Adapters[]
//   +12 UINT32 TotalAdapters módulos de filtro adjuntos en total
//   +16 UINT32 Flags         bit0: truncado (hay más de 32)
//   +20 UINT32 Reserved      0
//   +24 OHFILTER_ADAPTER_COUNTERS Adapters[32]  (328 bytes cada una)
//
// OHFILTER_ADAPTER_COUNTERS (328 bytes):
//   +0   WCHAR  Name[64]           \DEVICE\{GUID} del miniport base
//   +128 WCHAR  InstanceName[64]   nombre visible ("Wi-Fi", etc.)
//   +256 UINT64 NetLuid            NET_LUID.Value del miniport base
//   +264 UINT64 TxPackets          NET_BUFFERs enviados hacia abajo
//   +272 UINT64 TxBytes            suma de DataLength en TX
//   +280 UINT64 RxPackets          NET_BUFFERs indicados hacia arriba
//   +288 UINT64 RxBytes            suma de DataLength en RX
//   +296 UINT32 IfIndex            NET_IFINDEX del miniport base
//   +300 UINT32 State              0 desconocido, 1 en marcha,
//                                  2 pausando, 3 pausado,
//                                  4 desvinculando
//   +304 UINT32 MediaType          NDIS_MEDIUM del miniport base
//   +308 UINT32 PhysicalMediaType  NDIS_PHYSICAL_MEDIUM
//   +312 UINT32 LinkState          0 desconocido, 1 conectado,
//                                  2 desconectado
//   +316 UINT32 Reserved0          0
//   +320 UCHAR  MacAddress[6]      válida solo si MacValid != 0
//   +326 UCHAR  MacValid
//   +327 UCHAR  Reserved1          0 (+4 de relleno final)
//
// "Paquetes" = NET_BUFFERs que atravesaron el filtro; "bytes" = suma
// de NET_BUFFER_DATA_LENGTH (incluye cabecera L2, excluye FCS). Con
// LSO un NET_BUFFER puede representar varios segmentos TCP: los bytes
// son exactos, los paquetes cuentan NET_BUFFERs. Los contadores son
// monótonos salvo RESET_COUNTERS o reenlace del adaptador.

using System.Buffers.Binary;
using System.Text;

namespace OpenHotspot.FilterCtl;

internal static class Contract
{
    /// <summary>Ruta Win32 del dispositivo de control del driver.</summary>
    public const string DevicePath = @"\\.\OpenHotspotFilter";

    // CTL_CODE(FILE_DEVICE_NETWORK, función, METHOD_BUFFERED, acceso).
    // Ver cabecera del archivo y ohfilter_ioctl.h.
    public const uint IoctlGetVersion = 0x00126000;
    public const uint IoctlGetCounters = 0x00126004;
    public const uint IoctlResetCounters = 0x0012A008;

    /// <summary>OHFILTER_PROTOCOL_VERSION: coincidencia exacta.</summary>
    public const uint ProtocolVersion = 1;

    public const int RequestStructSize = 8;
    public const int VersionStructSize = 24;
    public const int CountersHeaderSize = 24;
    public const int MaxAdapters = 32;
    public const int AdapterEntrySize = 328;
    public const int CountersStructSize =
        CountersHeaderSize + MaxAdapters * AdapterEntrySize; // 10520
    public const int NameChars = 64;
    public const int InstanceChars = 64;

    /// <summary>OHFILTER_COUNTERS_FLAG_TRUNCATED.</summary>
    public const uint CountersFlagTruncated = 0x00000001;

    /// <summary>Entrada común a los tres IOCTL: OHFILTER_REQUEST.</summary>
    public static byte[] NewRequestBuffer()
    {
        var buffer = new byte[RequestStructSize];
        BinaryPrimitives.WriteUInt32LittleEndian(
            buffer.AsSpan(0), (uint)RequestStructSize);
        BinaryPrimitives.WriteUInt32LittleEndian(
            buffer.AsSpan(4), ProtocolVersion);
        return buffer;
    }
}

/// <summary>OHFILTER_VERSION_INFO ya interpretada.</summary>
internal sealed record FilterVersion(
    uint Size,
    uint ProtocolVersion,
    uint DriverMajor,
    uint DriverMinor,
    uint MaxAdapters)
{
    public bool ProtocolCompatible =>
        ProtocolVersion == Contract.ProtocolVersion;

    public static FilterVersion Parse(ReadOnlySpan<byte> buffer, int bytesReturned)
    {
        if (bytesReturned != Contract.VersionStructSize ||
            buffer.Length < Contract.VersionStructSize)
        {
            throw new FilterException(FilterErrorKind.Incompatible,
                $"el driver devolvió {bytesReturned} bytes para GET_VERSION " +
                $"y el contrato exige exactamente " +
                $"{Contract.VersionStructSize}.");
        }

        uint size = BinaryPrimitives.ReadUInt32LittleEndian(buffer[0..]);
        if (size != Contract.VersionStructSize)
        {
            throw new FilterException(FilterErrorKind.Incompatible,
                $"el driver declara Size={size} en GET_VERSION y el " +
                $"contrato exige {Contract.VersionStructSize}.");
        }

        return new FilterVersion(
            Size: size,
            ProtocolVersion: BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..]),
            DriverMajor: BinaryPrimitives.ReadUInt32LittleEndian(buffer[8..]),
            DriverMinor: BinaryPrimitives.ReadUInt32LittleEndian(buffer[12..]),
            MaxAdapters: BinaryPrimitives.ReadUInt32LittleEndian(buffer[16..]));
    }
}

/// <summary>Una entrada OHFILTER_ADAPTER_COUNTERS ya interpretada.</summary>
internal sealed record AdapterCounters(
    string Name,
    string InstanceName,
    ulong NetLuid,
    ulong TxPackets,
    ulong TxBytes,
    ulong RxPackets,
    ulong RxBytes,
    uint IfIndex,
    uint State,
    uint MediaType,
    uint PhysicalMediaType,
    uint LinkState,
    string? MacAddress)
{
    /// <summary>Nombre para mostrar: el visible, o el \DEVICE\{GUID}.</summary>
    public string DisplayName =>
        InstanceName.Length > 0 ? InstanceName : Name;

    /// <summary>Clave estable para casar muestras en --watch.</summary>
    public string Key => NetLuid != 0
        ? $"L{NetLuid}"
        : $"I{IfIndex}:{Name}";

    public string Estado => State switch
    {
        1 => "activo",
        2 => "pausando",
        3 => "pausado",
        4 => "desvinculando",
        _ => "desconocido",
    };

    public string Enlace => LinkState switch
    {
        1 => "conectado",
        2 => "sin enlace",
        _ => "—",
    };
}

/// <summary>OHFILTER_COUNTERS ya interpretada.</summary>
internal sealed record CountersSnapshot(
    IReadOnlyList<AdapterCounters> Adapters,
    uint TotalAdapters,
    bool Truncated);

internal static class CountersParser
{
    public static CountersSnapshot Parse(
        ReadOnlySpan<byte> buffer, int bytesReturned)
    {
        if (bytesReturned != Contract.CountersStructSize ||
            buffer.Length < Contract.CountersStructSize)
        {
            throw new FilterException(FilterErrorKind.Incompatible,
                $"el driver devolvió {bytesReturned} bytes para " +
                $"GET_COUNTERS y el contrato exige exactamente " +
                $"{Contract.CountersStructSize}.");
        }

        uint size = BinaryPrimitives.ReadUInt32LittleEndian(buffer[0..]);
        uint protocol = BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(buffer[8..]);
        uint total = BinaryPrimitives.ReadUInt32LittleEndian(buffer[12..]);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(buffer[16..]);

        if (size != Contract.CountersStructSize)
        {
            throw new FilterException(FilterErrorKind.Incompatible,
                $"el driver declara Size={size} en GET_COUNTERS y el " +
                $"contrato exige {Contract.CountersStructSize}.");
        }
        if (protocol != Contract.ProtocolVersion)
        {
            throw new FilterException(FilterErrorKind.Incompatible,
                $"el driver responde con el protocolo {protocol} y esta " +
                $"herramienta habla el {Contract.ProtocolVersion}.");
        }
        if (count > Contract.MaxAdapters)
        {
            throw new FilterException(FilterErrorKind.Incompatible,
                $"el driver dice que hay {count} adaptadores en la " +
                $"respuesta y el máximo del contrato es " +
                $"{Contract.MaxAdapters}.");
        }

        var adapters = new List<AdapterCounters>((int)count);
        for (int i = 0; i < (int)count; i++)
        {
            int offset = Contract.CountersHeaderSize +
                i * Contract.AdapterEntrySize;
            ReadOnlySpan<byte> entry =
                buffer.Slice(offset, Contract.AdapterEntrySize);

            string? mac = null;
            if (entry[326] != 0) // MacValid
            {
                mac = string.Join("-",
                    entry.Slice(320, 6).ToArray()
                        .Select(b => b.ToString("X2")));
            }

            adapters.Add(new AdapterCounters(
                Name: ReadName(entry.Slice(0, Contract.NameChars * 2)),
                InstanceName: ReadName(
                    entry.Slice(128, Contract.InstanceChars * 2)),
                NetLuid: BinaryPrimitives.ReadUInt64LittleEndian(entry[256..]),
                TxPackets: BinaryPrimitives.ReadUInt64LittleEndian(entry[264..]),
                TxBytes: BinaryPrimitives.ReadUInt64LittleEndian(entry[272..]),
                RxPackets: BinaryPrimitives.ReadUInt64LittleEndian(entry[280..]),
                RxBytes: BinaryPrimitives.ReadUInt64LittleEndian(entry[288..]),
                IfIndex: BinaryPrimitives.ReadUInt32LittleEndian(entry[296..]),
                State: BinaryPrimitives.ReadUInt32LittleEndian(entry[300..]),
                MediaType: BinaryPrimitives.ReadUInt32LittleEndian(entry[304..]),
                PhysicalMediaType:
                    BinaryPrimitives.ReadUInt32LittleEndian(entry[308..]),
                LinkState: BinaryPrimitives.ReadUInt32LittleEndian(entry[312..]),
                MacAddress: mac));
        }

        return new CountersSnapshot(
            adapters, total,
            (flags & Contract.CountersFlagTruncated) != 0);
    }

    private static string ReadName(ReadOnlySpan<byte> utf16)
    {
        string name = Encoding.Unicode.GetString(utf16);
        int nul = name.IndexOf('\0');
        if (nul >= 0)
            name = name[..nul];
        return name.Trim();
    }
}
