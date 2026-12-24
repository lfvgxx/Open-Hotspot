// Punto de entrada de OpenHotspot.Service.
//
// Modos:
//   (sin argumentos)  Servicio Windows: lo arranca el SCM como LocalSystem.
//                     Si se ejecuta a mano en una consola interactiva sin
//                     argumentos, explica cómo usarlo en vez de fallar con
//                     el error críptico de ServiceBase.
//   --console         Primer plano para depurar: mismo ServiceHost, salida
//                     por consola, Ctrl+C o Enter para parar limpiamente.
//                     Para arrancar el hotspot desde aquí hace falta una
//                     consola de administrador (el motor lo comprueba); el
//                     IPC y los diagnósticos funcionan sin elevar.
//   --help            Uso.
//
// Instalación (manual, hasta que haya instalador; consola de administrador):
//   sc.exe create OpenHotspot binPath= "C:\ruta\OpenHotspot.Service.exe" start= auto DisplayName= "Open Hotspot"
//   sc.exe description OpenHotspot "Punto de acceso Wi-Fi de Open Hotspot: aloja el motor elevado y atiende a la app por IPC local."
//   sc.exe start OpenHotspot
// Desinstalar: sc.exe stop OpenHotspot && sc.exe delete OpenHotspot
// Por defecto corre como LocalSystem (sin obj=), que es lo que necesita
// para ICS/Wi-Fi Direct y para leer la clave DPAPI ámbito máquina.

using System.Text;
using OpenHotspot.Core;

namespace OpenHotspot.Service;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] is "--help" or "-h" or "/?")
        {
            PrintUsage();
            return 0;
        }

        if (args.Length == 1 && args[0] == "--console")
            return RunConsole();

        if (args.Length == 0 && !Environment.UserInteractive)
        {
            // Arranque real como servicio Windows (protocolo SCM manual,
            // ver WindowsServiceRunner: ServiceBase exige un paquete NuGet).
            return WindowsServiceRunner.Run();
        }

        if (args.Length == 0)
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine(
                "OpenHotspot.Service es el servicio Windows de Open Hotspot: " +
                "normalmente lo arranca Windows como LocalSystem, no a mano.");
            Console.WriteLine();
            PrintUsage();
            return 2;
        }

        Console.OutputEncoding = Encoding.UTF8;
        Console.Error.WriteLine($"Argumento no reconocido: {string.Join(" ", args)}");
        PrintUsage();
        return 2;
    }

    private static int RunConsole()
    {
        Console.OutputEncoding = Encoding.UTF8;
        try { Console.InputEncoding = Encoding.UTF8; }
        catch (IOException) { /* consola redirigida */ }

        var host = new ServiceHost(
            isWindowsService: false,
            consoleMirror: message => Console.WriteLine(message));

        using var stopSignal = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stopSignal.Set();
        };

        try
        {
            host.Start();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"No se pudo iniciar: {ex.Message}");
            Console.Error.WriteLine($"Registro: {host.LogFilePath}");
            return 1;
        }

        Console.WriteLine(
            "Servicio en modo consola. La app/ohctl pueden conectar por IPC. " +
            "Pulsa Enter o Ctrl+C para parar limpiamente.");

        // Enter en un hilo aparte: con entrada redirigida ReadLine devuelve
        // null enseguida y no debe parar el servicio.
        if (!Console.IsInputRedirected)
        {
            _ = Task.Run(() =>
            {
                try { Console.ReadLine(); }
                catch { /* sin consola */ }
                stopSignal.Set();
            });
        }

        stopSignal.Wait();
        host.StopAsync().GetAwaiter().GetResult();
        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            OpenHotspot.Service — servicio Windows de Open Hotspot

            Uso:
              OpenHotspot.Service.exe            (lo arranca Windows como servicio)
              OpenHotspot.Service.exe --console  (primer plano, para depurar)
              OpenHotspot.Service.exe --help

            El servicio aloja el motor del hotspot elevado (LocalSystem) y
            atiende a la app/CLI por el named pipe local
            \\.\pipe\OpenHotspot.Service.v1, para que no necesiten
            administrador. Registra en %ProgramData%\OpenHotspot\logs.

            Instalar a mano (consola de administrador, hasta que haya
            instalador):
              sc.exe create OpenHotspot binPath= "C:\ruta\OpenHotspot.Service.exe" start= auto DisplayName= "Open Hotspot"
              sc.exe start OpenHotspot
            Desinstalar:
              sc.exe stop OpenHotspot
              sc.exe delete OpenHotspot
            """);
    }
}
