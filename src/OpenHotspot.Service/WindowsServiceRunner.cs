// Implementación manual del protocolo de servicio Windows por P/Invoke a
// advapi32.dll (StartServiceCtrlDispatcher / RegisterServiceCtrlHandlerEx /
// SetServiceStatus).
//
// Por qué a mano: System.ServiceProcess.ServiceBase no está en el ref pack
// de .NET 10 sin el paquete NuGet System.ServiceProcess.ServiceController
// (el tipo está reenviado a ese ensamblado), y este proyecto no usa paquetes
// externos. La API del SCM es pública, estable desde Windows NT y pequeña:
// registrar el ServiceMain, reportar estados y atender STOP/SHUTDOWN.
//
// Ciclo: el SCM llama a ServiceMain en un hilo suyo; ahí se registra el
// handler de control, se reporta START_PENDING, se arranca el ServiceHost
// (IPC + autoarranque opcional en segundo plano), se reporta RUNNING y se
// espera la señal de parada. STOP/SHUTDOWN llegan al handler en otro hilo:
// se reporta STOP_PENDING con wait hint, se despierta ServiceMain, que para
// el host limpiamente (hotspot incluido) y reporta STOPPED.

using System.Runtime.InteropServices;
using OpenHotspot.Core;

namespace OpenHotspot.Service;

internal static class WindowsServiceRunner
{
    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceStartPending = 0x00000002;
    private const uint ServiceStopPending = 0x00000003;
    private const uint ServiceRunning = 0x00000004;
    private const uint ServiceAcceptStop = 0x00000001;
    private const uint ServiceAcceptShutdown = 0x00000004;
    private const uint ServiceControlStop = 0x00000001;
    private const uint ServiceControlInterrogate = 0x00000004;
    private const uint ServiceControlShutdown = 0x00000005;
    private const int ErrorCallNotImplemented = 120;

    private delegate void ServiceMainCallback(int argc, IntPtr argv);
    private delegate int ServiceControlHandlerEx(
        uint control, uint eventType, IntPtr eventData, IntPtr context);

    // Los delegados pasados a código nativo deben vivir mientras el SCM
    // pueda llamarlos: campos estáticos, nunca locales.
    private static readonly ServiceMainCallback ServiceMainDelegate = ServiceMain;
    private static readonly ServiceControlHandlerEx HandlerDelegate = ControlHandler;

    private static readonly ManualResetEventSlim StopSignal = new(false);
    private static IntPtr _statusHandle;
    private static uint _checkPoint;
    private static HotspotLogger? _log;

    /// <summary>
    /// Entra en el despachador del SCM. Solo vuelve cuando el servicio se
    /// detiene. Devuelve 0 si la parada fue limpia, 1 si el SCM rechazó el
    /// arranque (p. ej. no lo lanzó el SCM).
    /// </summary>
    public static int Run()
    {
        _log = new HotspotLogger();
        IntPtr namePtr = Marshal.StringToHGlobalUni(WindowsServiceInfo.ServiceName);
        IntPtr tablePtr = Marshal.AllocHGlobal(
            Marshal.SizeOf<ServiceTableEntry>() * 2);
        try
        {
            var entry = new ServiceTableEntry
            {
                ServiceName = namePtr,
                ServiceProc = Marshal.GetFunctionPointerForDelegate(ServiceMainDelegate),
            };
            Marshal.StructureToPtr(entry, tablePtr, false);
            Marshal.StructureToPtr(
                new ServiceTableEntry(),
                tablePtr + Marshal.SizeOf<ServiceTableEntry>(), false);

            if (!StartServiceCtrlDispatcher(tablePtr))
            {
                int error = Marshal.GetLastWin32Error();
                _log.Error(
                    $"StartServiceCtrlDispatcher falló con error {error}. " +
                    "Este ejecutable solo entra en modo servicio cuando lo " +
                    "arranca el SCM de Windows; para depurar usa --console.");
                return 1;
            }
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(tablePtr);
            Marshal.FreeHGlobal(namePtr);
        }
    }

    private static void ServiceMain(int argc, IntPtr argv)
    {
        HotspotLogger log = _log ?? new HotspotLogger();
        ServiceHost? host = null;
        try
        {
            _statusHandle = RegisterServiceCtrlHandlerEx(
                WindowsServiceInfo.ServiceName, HandlerDelegate, IntPtr.Zero);
            if (_statusHandle == IntPtr.Zero)
            {
                log.Error(
                    "RegisterServiceCtrlHandlerEx falló con error " +
                    $"{Marshal.GetLastWin32Error()}; el servicio no puede arrancar.");
                return;
            }

            ReportStatus(ServiceStartPending, waitHintMs: 10_000);

            host = new ServiceHost(isWindowsService: true);
            host.Start();

            ReportStatus(
                ServiceRunning,
                controlsAccepted: ServiceAcceptStop | ServiceAcceptShutdown);

            StopSignal.Wait();

            ReportStatus(ServiceStopPending, waitHintMs: 30_000);
            host.StopAsync().GetAwaiter().GetResult();
            host = null;

            ReportStatus(ServiceStopped);
        }
        catch (Exception ex)
        {
            log.Error("El servicio Open Hotspot falló en ServiceMain.", ex);
            try
            {
                if (host is not null)
                    host.StopAsync().GetAwaiter().GetResult();
            }
            catch
            {
                // Ya se está saliendo por error.
            }
            ReportStatus(ServiceStopped, win32ExitCode: 1);
        }
    }

    private static int ControlHandler(
        uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case ServiceControlStop:
            case ServiceControlShutdown:
                // Reportar STOP_PENDING aquí mismo: el SCM deja de esperar
                // al RUNNING y da el wait hint para la parada limpia.
                ReportStatus(ServiceStopPending, waitHintMs: 30_000);
                StopSignal.Set();
                return 0;
            case ServiceControlInterrogate:
                return 0;
            default:
                return ErrorCallNotImplemented;
        }
    }

    private static void ReportStatus(
        uint currentState,
        uint controlsAccepted = 0,
        uint waitHintMs = 0,
        uint win32ExitCode = 0)
    {
        if (_statusHandle == IntPtr.Zero)
            return;

        bool pending = currentState is ServiceStartPending or ServiceStopPending;
        var status = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = currentState,
            ControlsAccepted = controlsAccepted,
            Win32ExitCode = win32ExitCode,
            ServiceSpecificExitCode = 0,
            CheckPoint = pending ? ++_checkPoint : 0,
            WaitHint = waitHintMs,
        };
        SetServiceStatus(_statusHandle, ref status);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceTableEntry
    {
        public IntPtr ServiceName;
        public IntPtr ServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [DllImport("advapi32.dll", EntryPoint = "StartServiceCtrlDispatcherW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool StartServiceCtrlDispatcher(IntPtr serviceTable);

    [DllImport("advapi32.dll", EntryPoint = "RegisterServiceCtrlHandlerExW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(
        string serviceName, ServiceControlHandlerEx handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool SetServiceStatus(
        IntPtr statusHandle, ref ServiceStatus serviceStatus);
}
