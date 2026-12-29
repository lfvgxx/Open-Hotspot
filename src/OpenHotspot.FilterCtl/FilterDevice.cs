// Acceso al dispositivo de control del driver ohfilter.sys
// (\\.\OpenHotspotFilter) por P/Invoke a kernel32, sin paquetes NuGet.
//
// Los errores Win32 se traducen a FilterException con un tipo
// (FilterErrorKind) para que Program.cs imprima un mensaje accionable
// en español: driver no instalado, falta administrador, versión
// incompatible, etc.

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenHotspot.FilterCtl;

internal enum FilterErrorKind
{
    /// <summary>El dispositivo no existe: driver no instalado/cargado.</summary>
    NotInstalled,

    /// <summary>ERROR_ACCESS_DENIED: falta PowerShell como administrador.</summary>
    AccessDenied,

    /// <summary>El driver responde pero no cumple el contrato/protocolo.</summary>
    Incompatible,

    /// <summary>Cualquier otro error Win32.</summary>
    Win32,
}

internal sealed class FilterException : Exception
{
    public FilterException(FilterErrorKind kind, string message, int win32Error = 0)
        : base(message)
    {
        Kind = kind;
        Win32Error = win32Error;
    }

    public FilterErrorKind Kind { get; }
    public int Win32Error { get; }
}

internal sealed class FilterDevice : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x00000080;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidFunction = 1;
    private const int ErrorNotSupported = 50;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorMoreData = 234;
    private const int ErrorNotFound = 1168; // STATUS_NOT_FOUND

    private readonly SafeFileHandle _handle;

    // Buffer de READ_CAPTURE reutilizable (M-15): antes cada sondeo
    // asignaba 256 KiB en el LOH (nat-dry-run sondea cada 20 ms:
    // ~12,5 MiB/s de basura). CaptureParser copia los datos de cada
    // paquete (ToArray), así que el CaptureBatch devuelto no retiene
    // este buffer y puede reutilizarse en la siguiente lectura. El
    // lock serializa lecturas concurrentes sobre el mismo buffer
    // (los llamantes actuales son de un solo hilo, pero el buffer
    // compartido no debe depender de eso).
    private readonly object _captureGate = new();
    private byte[]? _captureBuffer;

    private FilterDevice(SafeFileHandle handle) => _handle = handle;

    public static FilterDevice Open()
    {
        SafeFileHandle handle = CreateFile(
            Contract.DevicePath,
            GenericRead | GenericWrite,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            FileAttributeNormal,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw TranslateOpenError(error);
        }
        return new FilterDevice(handle);
    }

    public FilterVersion GetVersion()
    {
        var buffer = new byte[Contract.VersionStructSize];
        int returned = IoControl(
            Contract.IoctlGetVersion, Contract.NewRequestBuffer(), buffer);
        return FilterVersion.Parse(buffer, returned);
    }

    public CountersSnapshot GetCounters()
    {
        var buffer = new byte[Contract.CountersStructSize];
        int returned = IoControl(
            Contract.IoctlGetCounters, Contract.NewRequestBuffer(), buffer);
        return CountersParser.Parse(buffer, returned);
    }

    /// <summary>Pone a cero los contadores de todos los adaptadores.</summary>
    public void ResetCounters()
    {
        IoControl(
            Contract.IoctlResetCounters, Contract.NewRequestBuffer(), null);
    }

    /// <summary>
    /// Enciende o apaga la captura. Al apagar, el driver descarta lo
    /// que quede en cola: drena con ReadCapture antes de apagar.
    /// </summary>
    public CaptureStatus SetCapture(bool enabled)
    {
        var buffer = new byte[Contract.CaptureStatusStructSize];
        int returned = IoControl(
            Contract.IoctlSetCapture,
            Contract.NewCaptureConfigBuffer(enabled), buffer);
        return CaptureStatus.ParseHeader(buffer, returned, "SET_CAPTURE");
    }

    /// <summary>
    /// Inyecta una trama Ethernet completa por el adaptador indicado:
    /// hacia la red (InjectDirDown) o hacia la pila local
    /// (InjectDirUp). Solo a petición explícita; el driver no
    /// inyecta nada por su cuenta.
    /// </summary>
    public InjectStatus Inject(
        uint direction, uint ifIndex, ulong netLuid, byte[] frame)
    {
        var buffer = new byte[Contract.InjectStatusStructSize];
        int returned = IoControl(
            Contract.IoctlInject,
            Contract.NewInjectRequestBuffer(
                direction, ifIndex, netLuid, frame),
            buffer);
        return InjectStatus.Parse(buffer, returned);
    }

    /// <summary>
    /// Drena la cola de captura (registros completos). Reutiliza un
    /// buffer persistente de 256 KiB (M-15) y parsea solo los
    /// bytesReturned de esta lectura; el lote devuelto lleva copias
    /// propias de cada paquete, no vistas sobre el buffer.
    /// </summary>
    public CaptureBatch ReadCapture()
    {
        lock (_captureGate)
        {
            byte[] buffer = _captureBuffer ??=
                new byte[Contract.CaptureReadBufferSize];
            int returned = IoControl(
                Contract.IoctlReadCapture, Contract.NewRequestBuffer(), buffer);
            if (returned < 0 || returned > buffer.Length)
            {
                throw new FilterException(FilterErrorKind.Incompatible,
                    $"READ_CAPTURE devolvió {returned} bytes con un " +
                    $"buffer de {buffer.Length}.");
            }
            return CaptureParser.Parse(
                buffer.AsSpan(0, returned), returned);
        }
    }

    /// <summary>
    /// Comprueba que el protocolo del driver es compatible con esta
    /// herramienta. Se llama antes de counters/reset para dar un error
    /// claro en vez de interpretar basura.
    /// </summary>
    public FilterVersion EnsureCompatible()
    {
        FilterVersion version = GetVersion();
        if (!version.ProtocolCompatible)
        {
            throw new FilterException(FilterErrorKind.Incompatible,
                $"el driver habla el protocolo {version.ProtocolVersion} " +
                $"(driver {version.DriverMajor}.{version.DriverMinor}) " +
                $"y esta herramienta el {Contract.ProtocolVersion}.");
        }
        return version;
    }

    private int IoControl(uint ioctl, byte[]? input, byte[]? output)
    {
        bool ok = DeviceIoControl(
            _handle,
            ioctl,
            input,
            input?.Length ?? 0,
            output,
            output?.Length ?? 0,
            out int bytesReturned,
            IntPtr.Zero);

        if (!ok)
        {
            int error = Marshal.GetLastWin32Error();
            throw TranslateIoctlError(ioctl, error);
        }
        return bytesReturned;
    }

    private static FilterException TranslateOpenError(int error) => error switch
    {
        ErrorFileNotFound or ErrorPathNotFound => new FilterException(
            FilterErrorKind.NotInstalled,
            $"no existe el dispositivo {Contract.DevicePath}.", error),
        ErrorAccessDenied => new FilterException(
            FilterErrorKind.AccessDenied,
            $"acceso denegado al abrir {Contract.DevicePath}.", error),
        _ => new FilterException(
            FilterErrorKind.Win32,
            $"no se pudo abrir {Contract.DevicePath}: " +
            $"{new Win32Exception(error).Message} (error Win32 {error}).",
            error),
    };

    private static FilterException TranslateIoctlError(uint ioctl, int error)
    {
        string name = ioctl switch
        {
            Contract.IoctlGetVersion => "GET_VERSION",
            Contract.IoctlGetCounters => "GET_COUNTERS",
            Contract.IoctlResetCounters => "RESET_COUNTERS",
            Contract.IoctlSetCapture => "SET_CAPTURE",
            Contract.IoctlReadCapture => "READ_CAPTURE",
            Contract.IoctlInject => "INJECT",
            Contract.IoctlSetConsume => "SET_CONSUME",
            _ => $"0x{ioctl:X8}",
        };

        return error switch
        {
            ErrorAccessDenied => new FilterException(
                FilterErrorKind.AccessDenied,
                $"acceso denegado en {name}.", error),
            ErrorInvalidFunction or ErrorNotSupported => new FilterException(
                FilterErrorKind.Incompatible,
                $"el driver no reconoce el IOCTL {name} " +
                $"(error Win32 {error}).", error),
            ErrorInsufficientBuffer or ErrorMoreData => new FilterException(
                FilterErrorKind.Incompatible,
                $"el driver pide un buffer mayor en {name} " +
                $"(error Win32 {error}); probablemente es de otra " +
                "versión del protocolo.", error),
            ErrorNotFound => new FilterException(
                FilterErrorKind.Win32,
                $"el driver no encontró el adaptador destino en {name} " +
                $"(error Win32 {error}); comprueba el IfIndex con " +
                "«counters».", error),
            ErrorInvalidParameter => new FilterException(
                FilterErrorKind.Incompatible,
                $"el driver rechazó los parámetros de {name} " +
                $"(error Win32 {error}); probablemente es de otra " +
                "versión del protocolo.", error),
            _ => new FilterException(
                FilterErrorKind.Win32,
                $"{name} falló: {new Win32Exception(error).Message} " +
                $"(error Win32 {error}).", error),
        };
    }

    public void Dispose() => _handle.Dispose();

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint ioControlCode,
        byte[]? inBuffer,
        int inBufferSize,
        byte[]? outBuffer,
        int outBufferSize,
        out int bytesReturned,
        IntPtr overlapped);
}
