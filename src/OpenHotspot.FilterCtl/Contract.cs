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
//   OHFILTER_IOCTL_SET_CAPTURE (driver 0.2+, captura apagada por
//     defecto)
//     = CTL_CODE(0x12, 0x803, METHOD_BUFFERED, FILE_WRITE_ACCESS)
//     = 0x0012A00C
//     Entrada: OHFILTER_CAPTURE_CONFIG (24 bytes).
//     Salida : OHFILTER_CAPTURE_STATUS (56 bytes).
//
//   OHFILTER_IOCTL_READ_CAPTURE
//     = CTL_CODE(0x12, 0x804, METHOD_BUFFERED, FILE_READ_ACCESS)
//     = 0x00126010
//     Entrada: OHFILTER_REQUEST (8 bytes).
//     Salida : OHFILTER_CAPTURE_STATUS (56) + registros completos
//              OHFILTER_CAPTURE_RECORD (48 + CapturedLength cada uno),
//              sin partir registros entre llamadas. Buffer máximo
//              1 MiB; esta herramienta usa 256 KiB.
//
//   OHFILTER_IOCTL_INJECT (driver 0.3+, inyección)
//     = CTL_CODE(0x12, 0x805, METHOD_BUFFERED, FILE_WRITE_ACCESS)
//     = 0x0012A014
//
//   OHFILTER_IOCTL_SET_CONSUME (driver 0.4+, consumo NAT)
//     = CTL_CODE(0x12, 0x806, METHOD_BUFFERED, FILE_WRITE_ACCESS)
//     = 0x0012A018
//     Entrada: OHFILTER_CONSUME_CONFIG (72 bytes).
//     Salida : OHFILTER_CONSUME_STATUS (64 bytes).
//     Apagado por defecto; ohfilterctl NO lo enciende (eso es del
//     servicio en modo red propia). Solo se espeja el contrato y se
//     anuncia la capacidad en «version».
//     Entrada: OHFILTER_INJECT_REQUEST (40 bytes) + una trama
//              Ethernet completa (14..2048 bytes). Size de la
//              cabecera = tamaño total de la entrada.
//     Salida : OHFILTER_INJECT_STATUS (48 bytes) con los totales
//              inyectados/fallidos del adaptador destino.
//     Contrato completo: docs/CAPTURA-INYECCION.md.
//
// OHFILTER_INJECT_REQUEST (40 bytes) + trama:
//   +0  UINT32 Size          total cabecera + trama
//   +4  UINT32 Version       OHFILTER_PROTOCOL_VERSION (= 1)
//   +8  UINT32 Direction     0 = hacia la red, 1 = hacia la pila local
//   +12 UINT32 IfIndex       adaptador destino (0 = usar NetLuid)
//   +16 UINT64 NetLuid       adaptador destino (0 = usar IfIndex)
//   +24 UINT32 FrameLength   bytes de trama que siguen
//   +28 UINT32 Flags         0
//   +32 UINT32 Reserved      0
//   +36 UINT32 Reserved1     0
//
// OHFILTER_INJECT_STATUS (48 bytes):
//   +0  UINT32 Size, +4 Version, +8 Direction, +12 IfIndex
//   +16 UINT64 NetLuid, +24 UINT64 Injected, +32 UINT64 Failed
//   +40 UINT32 Reserved, +44 UINT32 Reserved1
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
    public const uint IoctlSetCapture = 0x0012A00C;
    public const uint IoctlReadCapture = 0x00126010;
    public const uint IoctlInject = 0x0012A014;
    public const uint IoctlSetConsume = 0x0012A018;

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

    /// <summary>OHFILTER_FEATURE_CAPTURE en GET_VERSION.Features.</summary>
    public const uint FeatureCapture = 0x00000001;

    /// <summary>OHFILTER_FEATURE_INJECT en GET_VERSION.Features.</summary>
    public const uint FeatureInject = 0x00000002;

    /// <summary>OHFILTER_FEATURE_CONSUME en GET_VERSION.Features.</summary>
    public const uint FeatureConsume = 0x00000004;

    public const int CaptureConfigStructSize = 24;
    public const int CaptureStatusStructSize = 56;
    public const int CaptureRecordHeaderSize = 48;
    public const int CaptureMaxFrame = 2048;
    public const int CaptureCapacity = 512; // driver 0.4+ (antes 128)
    public const uint CaptureFlagTruncated = 0x00000001;

    /// <summary>Buffer de salida de READ_CAPTURE que usa la herramienta.</summary>
    public const int CaptureReadBufferSize = 256 * 1024;

    /// <summary>Entrada de SET_CAPTURE: OHFILTER_CAPTURE_CONFIG.</summary>
    public static byte[] NewCaptureConfigBuffer(bool enabled)
    {
        var buffer = new byte[CaptureConfigStructSize];
        BinaryPrimitives.WriteUInt32LittleEndian(
            buffer.AsSpan(0), (uint)CaptureConfigStructSize);
        BinaryPrimitives.WriteUInt32LittleEndian(
            buffer.AsSpan(4), ProtocolVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(
            buffer.AsSpan(8), enabled ? 1u : 0u);
        // Flags y Reserved quedan a 0, como exige el contrato.
        return buffer;
    }

    public const int InjectRequestHeaderSize = 40;
    public const int InjectStatusStructSize = 48;
    public const int InjectMinFrame = 14;
    public const int InjectMaxFrame = 2048;
    public const uint InjectDirDown = 0; // hacia la red (TX)
    public const uint InjectDirUp = 1;   // hacia la pila local (RX)

    /// <summary>
    /// Entrada de INJECT: OHFILTER_INJECT_REQUEST + trama Ethernet
    /// completa. Size = tamaño total, como exige el contrato.
    /// </summary>
    public static byte[] NewInjectRequestBuffer(
        uint direction, uint ifIndex, ulong netLuid, byte[] frame)
    {
        var buffer = new byte[InjectRequestHeaderSize + frame.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(
            buffer.AsSpan(0), (uint)buffer.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(
            buffer.AsSpan(4), ProtocolVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(
            buffer.AsSpan(8), direction);
        BinaryPrimitives.WriteUInt32LittleEndian(
            buffer.AsSpan(12), ifIndex);
        BinaryPrimitives.WriteUInt64LittleEndian(
            buffer.AsSpan(16), netLuid);
        BinaryPrimitives.WriteUInt32LittleEndian(
            buffer.AsSpan(24), (uint)frame.Length);
        // Flags y Reserved quedan a 0, como exige el contrato.
        frame.CopyTo(buffer.AsSpan(InjectRequestHeaderSize));
        return buffer;
    }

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
    uint MaxAdapters,
    uint Features)
{
    public bool ProtocolCompatible =>
        ProtocolVersion == Contract.ProtocolVersion;

    /// <summary>El driver soporta captura (0.2+; en 0.1 Features=0).</summary>
    public bool CaptureSupported =>
        (Features & Contract.FeatureCapture) != 0;

    /// <summary>El driver soporta inyección (0.3+).</summary>
    public bool InjectSupported =>
        (Features & Contract.FeatureInject) != 0;

    /// <summary>El driver soporta consumo NAT (0.4+).</summary>
    public bool ConsumeSupported =>
        (Features & Contract.FeatureConsume) != 0;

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
            MaxAdapters: BinaryPrimitives.ReadUInt32LittleEndian(buffer[16..]),
            Features: BinaryPrimitives.ReadUInt32LittleEndian(buffer[20..]));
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

/// <summary>OHFILTER_CAPTURE_STATUS ya interpretada.</summary>
internal sealed record CaptureStatus(
    bool Enabled,
    uint Queued,
    uint Capacity,
    uint PacketCount,
    uint BytesUsed,
    ulong Captured,
    ulong Dropped,
    ulong Truncated)
{
    public static CaptureStatus ParseHeader(
        ReadOnlySpan<byte> buffer, int bytesReturned, string ioctl)
    {
        if (bytesReturned < Contract.CaptureStatusStructSize ||
            buffer.Length < Contract.CaptureStatusStructSize)
        {
            throw new FilterException(FilterErrorKind.Incompatible,
                $"el driver devolvió {bytesReturned} bytes para {ioctl} " +
                $"y el contrato exige al menos " +
                $"{Contract.CaptureStatusStructSize}.");
        }
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(buffer[0..]);
        uint protocol = BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..]);
        if (size != Contract.CaptureStatusStructSize ||
            protocol != Contract.ProtocolVersion)
        {
            throw new FilterException(FilterErrorKind.Incompatible,
                $"cabecera de captura incompatible en {ioctl} " +
                $"(Size={size}, protocolo {protocol}).");
        }
        return new CaptureStatus(
            Enabled: BinaryPrimitives.ReadUInt32LittleEndian(buffer[8..]) != 0,
            Queued: BinaryPrimitives.ReadUInt32LittleEndian(buffer[12..]),
            Capacity: BinaryPrimitives.ReadUInt32LittleEndian(buffer[16..]),
            PacketCount: BinaryPrimitives.ReadUInt32LittleEndian(buffer[20..]),
            BytesUsed: BinaryPrimitives.ReadUInt32LittleEndian(buffer[24..]),
            Captured: BinaryPrimitives.ReadUInt64LittleEndian(buffer[32..]),
            Dropped: BinaryPrimitives.ReadUInt64LittleEndian(buffer[40..]),
            Truncated: BinaryPrimitives.ReadUInt64LittleEndian(buffer[48..]));
    }
}

/// <summary>Un paquete capturado: cabecera del registro + trama.</summary>
internal sealed record CapturedPacket(
    uint Direction,
    uint IfIndex,
    uint OriginalLength,
    uint Flags,
    ulong Sequence,
    ulong Timestamp100ns,
    ulong NetLuid,
    byte[] Data)
{
    public bool IsTx => Direction == 0;
    public bool Truncated =>
        (Flags & Contract.CaptureFlagTruncated) != 0;
}

/// <summary>Respuesta completa de READ_CAPTURE ya interpretada.</summary>
internal sealed record CaptureBatch(
    CaptureStatus Status,
    IReadOnlyList<CapturedPacket> Packets);

internal static class CaptureParser
{
    public static CaptureBatch Parse(
        ReadOnlySpan<byte> buffer, int bytesReturned)
    {
        CaptureStatus status = CaptureStatus.ParseHeader(
            buffer, bytesReturned, "READ_CAPTURE");
        if (status.BytesUsed != (uint)bytesReturned ||
            status.BytesUsed > (uint)buffer.Length)
        {
            throw new FilterException(FilterErrorKind.Incompatible,
                $"READ_CAPTURE declara BytesUsed={status.BytesUsed} y " +
                $"devolvió {bytesReturned} bytes.");
        }

        var packets = new List<CapturedPacket>();
        int offset = Contract.CaptureStatusStructSize;
        for (uint i = 0; i < status.PacketCount; i++)
        {
            if (offset + Contract.CaptureRecordHeaderSize > bytesReturned)
                throw BadRecord(i, "cabecera fuera de la respuesta");
            ReadOnlySpan<byte> header = buffer.Slice(
                offset, Contract.CaptureRecordHeaderSize);
            uint recordSize =
                BinaryPrimitives.ReadUInt32LittleEndian(header[0..]);
            uint capturedLength =
                BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
            if (capturedLength > Contract.CaptureMaxFrame ||
                recordSize != (uint)(Contract.CaptureRecordHeaderSize +
                                     capturedLength) ||
                offset + recordSize > (uint)bytesReturned)
            {
                throw BadRecord(i,
                    $"RecordSize={recordSize}, " +
                    $"CapturedLength={capturedLength}");
            }
            packets.Add(new CapturedPacket(
                Direction: BinaryPrimitives.ReadUInt32LittleEndian(header[4..]),
                IfIndex: BinaryPrimitives.ReadUInt32LittleEndian(header[8..]),
                OriginalLength:
                    BinaryPrimitives.ReadUInt32LittleEndian(header[12..]),
                Flags: BinaryPrimitives.ReadUInt32LittleEndian(header[20..]),
                Sequence: BinaryPrimitives.ReadUInt64LittleEndian(header[24..]),
                Timestamp100ns:
                    BinaryPrimitives.ReadUInt64LittleEndian(header[32..]),
                NetLuid: BinaryPrimitives.ReadUInt64LittleEndian(header[40..]),
                Data: buffer.Slice(
                    offset + Contract.CaptureRecordHeaderSize,
                    (int)capturedLength).ToArray()));
            offset += (int)recordSize;
        }
        if (offset != bytesReturned)
        {
            throw new FilterException(FilterErrorKind.Incompatible,
                $"READ_CAPTURE: los registros ocupan {offset} bytes y " +
                $"la respuesta trae {bytesReturned}.");
        }
        return new CaptureBatch(status, packets);
    }

    private static FilterException BadRecord(uint index, string detail) =>
        new(FilterErrorKind.Incompatible,
            $"registro de captura {index} inválido ({detail}); " +
            "driver y herramienta no son de la misma versión.");
}

/// <summary>OHFILTER_INJECT_STATUS ya interpretada.</summary>
internal sealed record InjectStatus(
    uint Direction,
    uint IfIndex,
    ulong NetLuid,
    ulong Injected,
    ulong Failed)
{
    public static InjectStatus Parse(
        ReadOnlySpan<byte> buffer, int bytesReturned)
    {
        if (bytesReturned != Contract.InjectStatusStructSize ||
            buffer.Length < Contract.InjectStatusStructSize)
        {
            throw new FilterException(FilterErrorKind.Incompatible,
                $"el driver devolvió {bytesReturned} bytes para INJECT " +
                $"y el contrato exige exactamente " +
                $"{Contract.InjectStatusStructSize}.");
        }
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(buffer[0..]);
        uint protocol = BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..]);
        if (size != Contract.InjectStatusStructSize ||
            protocol != Contract.ProtocolVersion)
        {
            throw new FilterException(FilterErrorKind.Incompatible,
                $"cabecera de inyección incompatible " +
                $"(Size={size}, protocolo {protocol}).");
        }
        return new InjectStatus(
            Direction: BinaryPrimitives.ReadUInt32LittleEndian(buffer[8..]),
            IfIndex: BinaryPrimitives.ReadUInt32LittleEndian(buffer[12..]),
            NetLuid: BinaryPrimitives.ReadUInt64LittleEndian(buffer[16..]),
            Injected: BinaryPrimitives.ReadUInt64LittleEndian(buffer[24..]),
            Failed: BinaryPrimitives.ReadUInt64LittleEndian(buffer[32..]));
    }
}
