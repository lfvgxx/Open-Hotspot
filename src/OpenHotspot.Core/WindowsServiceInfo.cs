// Consulta de estado de un servicio Windows vía SCM (advapi32), sin NuGet:
// System.ServiceProcess.ServiceController no se usa para no depender de qué
// traiga el ref pack; OpenSCManager/OpenService/QueryServiceStatusEx son
// API pública estable y bastan para saber si el servicio OpenHotspot está
// instalado y corriendo (diagnóstico y mensajes de error del cliente IPC).
//
// Solo lectura: nunca arranca/para servicios desde Core. Arrancar el
// servicio es decisión del usuario/instalador (services.msc, sc.exe).

using System.Runtime.InteropServices;

namespace OpenHotspot.Core;

/// <summary>Estado de un servicio según el SCM.</summary>
public enum WindowsServiceState
{
    /// <summary>No se pudo consultar (sin permiso, SCM no responde...).</summary>
    Desconocido,

    /// <summary>El servicio no existe en este Windows.</summary>
    NoInstalado,

    Detenido,
    Arrancando,
    Corriendo,
    Deteniendo,
    Pausado,
    Otro,
}

/// <summary>Foto de un servicio: instalado o no, estado y tipo de arranque.</summary>
public sealed record WindowsServiceStatus(
    string ServiceName,
    WindowsServiceState State,
    int? ProcessId,
    string? StartTypeText)
{
    public bool IsInstalled => State != WindowsServiceState.NoInstalado;
    public bool IsRunning => State == WindowsServiceState.Corriendo;
}

public static class WindowsServiceInfo
{
    /// <summary>Nombre del servicio Windows de Open Hotspot.</summary>
    public const string ServiceName = "OpenHotspot";

    /// <summary>Nombre visible del servicio en services.msc.</summary>
    public const string ServiceDisplayName = "Open Hotspot";

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceQueryConfig = 0x0001;
    private const int ScStatusProcessInfo = 0;
    private const int ErrorServiceDoesNotExist = 1060;

    /// <summary>
    /// Consulta el servicio indicado. Nunca lanza: ante cualquier fallo
    /// devuelve Estado=Desconocido (o NoInstalado si el SCM dice que no
    /// existe).
    /// </summary>
    public static WindowsServiceStatus Query(string serviceName = ServiceName)
    {
        if (!OperatingSystem.IsWindows())
            return new WindowsServiceStatus(serviceName, WindowsServiceState.Desconocido, null, null);

        IntPtr scManager = IntPtr.Zero;
        IntPtr service = IntPtr.Zero;
        try
        {
            scManager = OpenSCManager(null, null, ScManagerConnect);
            if (scManager == IntPtr.Zero)
                return Unknown(serviceName);

            service = OpenService(
                scManager, serviceName, ServiceQueryStatus | ServiceQueryConfig);
            if (service == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                return error == ErrorServiceDoesNotExist
                    ? new WindowsServiceStatus(
                        serviceName, WindowsServiceState.NoInstalado, null, null)
                    : Unknown(serviceName);
            }

            var status = new ServiceStatusProcess();
            if (!QueryServiceStatusEx(
                    service, ScStatusProcessInfo, ref status,
                    Marshal.SizeOf<ServiceStatusProcess>(), out _))
            {
                return Unknown(serviceName);
            }

            WindowsServiceState state = status.CurrentState switch
            {
                1 => WindowsServiceState.Detenido,      // SERVICE_STOPPED
                2 => WindowsServiceState.Arrancando,    // SERVICE_START_PENDING
                3 => WindowsServiceState.Deteniendo,    // SERVICE_STOP_PENDING
                4 => WindowsServiceState.Corriendo,     // SERVICE_RUNNING
                7 => WindowsServiceState.Pausado,       // SERVICE_PAUSED
                _ => WindowsServiceState.Otro,
            };

            int? pid = status.ProcessId > 0 ? (int)status.ProcessId : null;
            return new WindowsServiceStatus(
                serviceName, state, pid, QueryStartTypeText(service));
        }
        catch (Exception ex) when (ex is DllNotFoundException
                                       or EntryPointNotFoundException)
        {
            return Unknown(serviceName);
        }
        finally
        {
            if (service != IntPtr.Zero)
                CloseServiceHandle(service);
            if (scManager != IntPtr.Zero)
                CloseServiceHandle(scManager);
        }
    }

    private static WindowsServiceStatus Unknown(string serviceName) =>
        new(serviceName, WindowsServiceState.Desconocido, null, null);

    private static string? QueryStartTypeText(IntPtr service)
    {
        // QUERY_SERVICE_CONFIG: solo interesa dwStartType (offset 4).
        const int bufferSize = 8192;
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            if (!QueryServiceConfig(service, buffer, bufferSize, out _))
                return null;
            uint startType = (uint)Marshal.ReadInt32(buffer, 4);
            return startType switch
            {
                2 => "automático",
                3 => "manual",
                4 => "deshabilitado",
                0 => "arranque del sistema",
                1 => "arranque del kernel",
                _ => null,
            };
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr OpenSCManager(
        string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr OpenService(
        IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool QueryServiceStatusEx(
        IntPtr service, int infoLevel, ref ServiceStatusProcess buffer,
        int bufferSize, out int bytesNeeded);

    [DllImport("advapi32.dll", EntryPoint = "QueryServiceConfigW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryServiceConfig(
        IntPtr service, IntPtr buffer, int bufferSize, out int bytesNeeded);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
