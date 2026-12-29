// Cliente del dispositivo de control del driver ohfilter.sys para el
// servicio (integracion captura -> NAT -> inyeccion, T010/T011).
//
// Espejo del contrato driver/ohfilter/ohfilter_ioctl.h (protocolo v1
// aditivo). ohfilterctl tiene su propio espejo para diagnostico
// (src/OpenHotspot.FilterCtl/Contract.cs); si cambia la cabecera,
// cambian los dos espejos y docs/CAPTURA-INYECCION.md +
// docs/INTEGRACION-NAT.md en el mismo commit.
//
// Seguridad: el dispositivo solo lo pueden abrir SYSTEM y
// administradores (ACL del driver). El servicio corre como
// LocalSystem; en modo directo hace falta consola de administrador,
// igual que para el resto de la red propia. Sin driver instalado o
// sin las capacidades de captura/inyeccion/consumo, TryOpen devuelve
// null con el motivo y el motor cae a la ruta WinNAT/ICS de siempre:
// nunca se arranca un NAT a medias.

using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OpenHotspot.Nat;

namespace OpenHotspot.Core;

/// <summary>Identidad de un adaptador segun GET_COUNTERS del driver.</summary>
internal sealed record FilterAdapterInfo(
    string Name,
    string InstanceName,
    ulong NetLuid,
    uint IfIndex,
    uint State,
    byte[]? MacAddress)
{
    public string DisplayName => InstanceName.Length > 0 ? InstanceName : Name;
    public bool Running => State == 1;
}

/// <summary>Estado de captura segun el driver (acumulativo).</summary>
internal sealed record FilterCaptureStatus(
    bool Enabled, uint Queued, uint Capacity,
    ulong Captured, ulong Dropped, ulong Truncated);

/// <summary>Estado de consumo NAT segun el driver (acumulativo).</summary>
internal sealed record FilterConsumeStatus(
    bool Enabled, ulong ConsumedClient, ulong ConsumedUpstream);

internal sealed class FilterDriverClient : IDisposable
{
    private const string DevicePath = @"\\.\OpenHotspotFilter";
    private const uint ProtocolVersion = 1;
    private const uint IoctlGetVersion = 0x00126000;
    private const uint IoctlGetCounters = 0x00126004;
    private const uint IoctlSetCapture = 0x0012A00C;
    private const uint IoctlReadCapture = 0x00126010;
    private const uint IoctlInject = 0x0012A014;
    private const uint IoctlSetConsume = 0x0012A018;
    private const uint FeatureCapture = 0x00000001;
    private const uint FeatureInject = 0x00000002;
    private const uint FeatureConsume = 0x00000004;

    private const int VersionStructSize = 24;
    private const int CountersHeaderSize = 24;
    private const int MaxAdapters = 32;
    private const int AdapterEntrySize = 328;
    private const int CountersStructSize =
        CountersHeaderSize + MaxAdapters * AdapterEntrySize;
    private const int CaptureConfigStructSize = 24;
    private const int CaptureStatusStructSize = 56;
    private const int CaptureRecordHeaderSize = 48;
    private const int CaptureMaxFrame = 2048;
    private const int InjectRequestHeaderSize = 40;
    private const int InjectStatusStructSize = 48;
    private const int ConsumeConfigStructSize = 72;
    private const int ConsumeStatusStructSize = 64;

    /// <summary>Buffer de READ_CAPTURE: drena la cola (512 huecos) en 1-2 llamadas.</summary>
    private const int CaptureReadBufferSize = 1024 * 1024;

    private readonly SafeFileHandle _handle;
    private readonly byte[] _readBuffer = new byte[CaptureReadBufferSize];
    private bool _disposed;

    public uint DriverMajor { get; }
    public uint DriverMinor { get; }
    public uint Features { get; }

    public bool SupportsNatIntegration =>
        (Features & (FeatureCapture | FeatureInject | FeatureConsume))
        == (FeatureCapture | FeatureInject | FeatureConsume);

    private FilterDriverClient(
        SafeFileHandle handle, uint major, uint minor, uint features)
    {
        _handle = handle;
        DriverMajor = major;
        DriverMinor = minor;
        Features = features;
    }

    /// <summary>
    /// Abre el dispositivo y comprueba protocolo/capacidades. Null si
    /// el driver no esta instalado, no responde o es anterior a la
    /// integracion NAT (0.4); <paramref name="reason"/> explica por
    /// que en espanol para el log.
    /// </summary>
    public static FilterDriverClient? TryOpen(out string reason)
    {
        SafeFileHandle handle = CreateFile(
            DevicePath, 0x80000000 | 0x40000000, 0x00000001 | 0x00000002,
            IntPtr.Zero, 3, 0x00000080, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            reason = error == 5
                ? "acceso denegado al dispositivo del driver (hace falta SYSTEM/administrador)"
                : $"no se pudo abrir el dispositivo del driver (error Win32 {error}: " +
                  $"{new Win32Exception(error).Message}); probablemente ohfilter.sys no esta instalado";
            return null;
        }

        var client = new FilterDriverClient(handle, 0, 0, 0);
        try
        {
            var buffer = new byte[VersionStructSize];
            int returned = client.IoControl(
                IoctlGetVersion, RequestBuffer(), buffer);
            if (returned != VersionStructSize
                || ReadU32(buffer, 0) != VersionStructSize
                || ReadU32(buffer, 4) != ProtocolVersion)
            {
                reason = "el driver responde con un protocolo incompatible";
                client.Dispose();
                return null;
            }
            var opened = new FilterDriverClient(
                handle, ReadU32(buffer, 8), ReadU32(buffer, 12),
                ReadU32(buffer, 20));
            // El handle ya lo posee `opened`; no disponer `client`.
            if (!opened.SupportsNatIntegration)
            {
                reason = $"driver {opened.DriverMajor}.{opened.DriverMinor} sin " +
                         "captura+inyeccion+consumo (hace falta 0.4+)";
                opened.Dispose();
                return null;
            }
            reason = "";
            return opened;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            reason = $"el driver no respondio a GET_VERSION ({ex.Message})";
            client.Dispose();
            return null;
        }
    }

    public IReadOnlyList<FilterAdapterInfo> GetAdapters()
    {
        var buffer = new byte[CountersStructSize];
        int returned = IoControl(IoctlGetCounters, RequestBuffer(), buffer);
        if (returned != CountersStructSize
            || ReadU32(buffer, 0) != CountersStructSize
            || ReadU32(buffer, 4) != ProtocolVersion)
            throw new IOException("GET_COUNTERS devolvio una respuesta incompatible.");
        uint count = Math.Min(ReadU32(buffer, 8), (uint)MaxAdapters);
        var adapters = new List<FilterAdapterInfo>((int)count);
        for (int i = 0; i < count; i++)
        {
            int offset = CountersHeaderSize + i * AdapterEntrySize;
            byte[]? mac = buffer[offset + 326] != 0
                ? buffer[(offset + 320)..(offset + 326)]
                : null;
            adapters.Add(new FilterAdapterInfo(
                Name: ReadName(buffer.AsSpan(offset, 128)),
                InstanceName: ReadName(buffer.AsSpan(offset + 128, 128)),
                NetLuid: BinaryPrimitives.ReadUInt64LittleEndian(
                    buffer.AsSpan(offset + 256)),
                IfIndex: ReadU32(buffer, offset + 296),
                State: ReadU32(buffer, offset + 300),
                MacAddress: mac));
        }
        return adapters;
    }

    public FilterCaptureStatus SetCapture(bool enabled)
    {
        var input = new byte[CaptureConfigStructSize];
        WriteU32(input, 0, CaptureConfigStructSize);
        WriteU32(input, 4, ProtocolVersion);
        WriteU32(input, 8, enabled ? 1u : 0u);
        var output = new byte[CaptureStatusStructSize];
        int returned = IoControl(IoctlSetCapture, input, output);
        return ParseCaptureStatus(output, returned, "SET_CAPTURE");
    }

    /// <summary>
    /// Drena la cola de captura en <paramref name="sink"/> (se limpia
    /// antes). Devuelve el estado del driver tras el drenaje.
    /// </summary>
    public FilterCaptureStatus ReadCapture(List<CapturedFrame> sink)
    {
        sink.Clear();
        int returned = IoControl(
            IoctlReadCapture, RequestBuffer(), _readBuffer);
        FilterCaptureStatus status = ParseCaptureStatus(
            _readBuffer, returned, "READ_CAPTURE");
        uint packetCount = ReadU32(_readBuffer, 20);
        uint bytesUsed = ReadU32(_readBuffer, 24);
        if (bytesUsed != (uint)returned)
            throw new IOException(
                $"READ_CAPTURE declara {bytesUsed} bytes y devolvio {returned}.");
        int offset = CaptureStatusStructSize;
        for (uint i = 0; i < packetCount; i++)
        {
            if (offset + CaptureRecordHeaderSize > returned)
                throw new IOException("Registro de captura fuera de la respuesta.");
            uint recordSize = ReadU32(_readBuffer, offset);
            uint capturedLength = ReadU32(_readBuffer, offset + 16);
            if (capturedLength > CaptureMaxFrame
                || recordSize != CaptureRecordHeaderSize + capturedLength
                || offset + recordSize > (uint)returned)
                throw new IOException("Registro de captura invalido.");
            sink.Add(new CapturedFrame(
                Direction: (CapturedDirection)ReadU32(_readBuffer, offset + 4),
                IfIndex: ReadU32(_readBuffer, offset + 8),
                NetLuid: BinaryPrimitives.ReadUInt64LittleEndian(
                    _readBuffer.AsSpan(offset + 40)),
                Frame: _readBuffer[
                    (offset + CaptureRecordHeaderSize)..
                    (offset + CaptureRecordHeaderSize + (int)capturedLength)],
                Truncated: (ReadU32(_readBuffer, offset + 20) & 1) != 0,
                Sequence: BinaryPrimitives.ReadUInt64LittleEndian(
                    _readBuffer.AsSpan(offset + 24))));
            offset += (int)recordSize;
        }
        return status;
    }

    /// <summary>Inyecta una trama hacia la red (DOWN) por el adaptador.</summary>
    public (ulong Injected, ulong Failed) InjectDown(
        uint ifIndex, ulong netLuid, byte[] frame)
    {
        if (frame.Length is < 14 or > CaptureMaxFrame)
            throw new ArgumentException(
                $"Trama de {frame.Length} bytes fuera del rango inyectable.",
                nameof(frame));
        var input = new byte[InjectRequestHeaderSize + frame.Length];
        WriteU32(input, 0, (uint)input.Length);
        WriteU32(input, 4, ProtocolVersion);
        WriteU32(input, 8, 0); // DOWN, hacia la red
        WriteU32(input, 12, ifIndex);
        BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(16), netLuid);
        WriteU32(input, 24, (uint)frame.Length);
        frame.CopyTo(input.AsSpan(InjectRequestHeaderSize));
        var output = new byte[InjectStatusStructSize];
        int returned = IoControl(IoctlInject, input, output);
        if (returned != InjectStatusStructSize
            || ReadU32(output, 0) != InjectStatusStructSize)
            throw new IOException("INJECT devolvio una respuesta incompatible.");
        return (
            BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(24)),
            BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(32)));
    }

    public FilterConsumeStatus SetConsume(
        bool enabled,
        uint downstreamIfIndex = 0, ulong downstreamNetLuid = 0,
        uint upstreamIfIndex = 0, ulong upstreamNetLuid = 0,
        IPAddress? internalNetwork = null, IPAddress? internalMask = null,
        IPAddress? gateway = null, IPAddress? external = null,
        ushort portRangeStart = 0, ushort portRangeEnd = 0)
    {
        var input = new byte[ConsumeConfigStructSize];
        WriteU32(input, 0, ConsumeConfigStructSize);
        WriteU32(input, 4, ProtocolVersion);
        WriteU32(input, 8, enabled ? 1u : 0u);
        if (enabled)
        {
            WriteU32(input, 16, downstreamIfIndex);
            WriteU32(input, 20, upstreamIfIndex);
            BinaryPrimitives.WriteUInt64LittleEndian(
                input.AsSpan(24), downstreamNetLuid);
            BinaryPrimitives.WriteUInt64LittleEndian(
                input.AsSpan(32), upstreamNetLuid);
            WriteIp(input, 40, internalNetwork);
            WriteIp(input, 44, internalMask);
            WriteIp(input, 48, gateway);
            WriteIp(input, 52, external);
            WriteU32(input, 56, portRangeStart);
            WriteU32(input, 60, portRangeEnd);
        }
        var output = new byte[ConsumeStatusStructSize];
        int returned = IoControl(IoctlSetConsume, input, output);
        if (returned != ConsumeStatusStructSize
            || ReadU32(output, 0) != ConsumeStatusStructSize
            || ReadU32(output, 4) != ProtocolVersion)
            throw new IOException("SET_CONSUME devolvio una respuesta incompatible.");
        return new FilterConsumeStatus(
            Enabled: ReadU32(output, 8) != 0,
            ConsumedClient: BinaryPrimitives.ReadUInt64LittleEndian(
                output.AsSpan(48)),
            ConsumedUpstream: BinaryPrimitives.ReadUInt64LittleEndian(
                output.AsSpan(56)));
    }

    private static FilterCaptureStatus ParseCaptureStatus(
        byte[] buffer, int returned, string ioctl)
    {
        if (returned < CaptureStatusStructSize
            || ReadU32(buffer, 0) != CaptureStatusStructSize
            || ReadU32(buffer, 4) != ProtocolVersion)
            throw new IOException($"{ioctl} devolvio una cabecera incompatible.");
        return new FilterCaptureStatus(
            Enabled: ReadU32(buffer, 8) != 0,
            Queued: ReadU32(buffer, 12),
            Capacity: ReadU32(buffer, 16),
            Captured: BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(32)),
            Dropped: BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(40)),
            Truncated: BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(48)));
    }

    private static byte[] RequestBuffer()
    {
        var buffer = new byte[8];
        WriteU32(buffer, 0, 8);
        WriteU32(buffer, 4, ProtocolVersion);
        return buffer;
    }

    private int IoControl(uint ioctl, byte[] input, byte[] output)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bool ok = DeviceIoControl(
            _handle, ioctl, input, input.Length,
            output, output.Length, out int returned, IntPtr.Zero);
        if (!ok)
        {
            int error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error,
                $"IOCTL 0x{ioctl:X8} fallo: {new Win32Exception(error).Message} " +
                $"(error Win32 {error})");
        }
        return returned;
    }

    private static uint ReadU32(byte[] buffer, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset));

    private static void WriteU32(byte[] buffer, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), value);

    private static void WriteIp(byte[] buffer, int offset, IPAddress? ip)
    {
        byte[] bytes = ip?.GetAddressBytes()
            ?? throw new ArgumentNullException(nameof(ip));
        if (bytes.Length != 4)
            throw new ArgumentException($"Solo IPv4: {ip}", nameof(ip));
        bytes.CopyTo(buffer.AsSpan(offset));
    }

    private static string ReadName(ReadOnlySpan<byte> utf16)
    {
        string name = System.Text.Encoding.Unicode.GetString(utf16);
        int nul = name.IndexOf('\0');
        return (nul >= 0 ? name[..nul] : name).Trim();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Cerrar el ultimo handle apaga captura y consumo en el
        // driver (fail-open); quien para ordenadamente ya los apago.
        _handle.Dispose();
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition,
        uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device, uint ioControlCode,
        byte[]? inBuffer, int inBufferSize,
        byte[]? outBuffer, int outBufferSize,
        out int bytesReturned, IntPtr overlapped);
}
