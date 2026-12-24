using System.Text;
using OpenHotspot.Core;

namespace OpenHotspot.Cli;

/// <summary>
/// ohctl — control por consola de Open Hotspot.
///
/// Códigos de salida:
///   0  correcto
///   1  error de ejecución (HotspotException u otro), incluido
///      «stop»/«clients» cuando no hay hotspot en marcha
///   2  uso incorrecto (comando u opción no reconocidos, falta un valor;
///      también ejecutar ohctl sin argumentos)
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try { Console.InputEncoding = Encoding.UTF8; }
        catch (IOException) { /* consola redirigida: no pasa nada */ }

        if (args.Length == 0)
        {
            PrintUsage();
            return 2;
        }

        string command = args[0].ToLowerInvariant();
        string[] rest = args[1..];

        try
        {
            return command switch
            {
                "start" => await StartAsync(rest),
                "stop" => await StopAsync(rest),
                "status" => Status(rest),
                "clients" => Clients(rest),
                "help" or "--help" or "-h" or "/?" => Help(rest),
                _ => UnknownCommand(args[0]),
            };
        }
        catch (HotspotException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error inesperado: {ex.Message}");
            return 1;
        }
    }

    // ------------------------------------------------------------------
    // start
    // ------------------------------------------------------------------

    private static async Task<int> StartAsync(string[] args)
    {
        string? ssid = null;
        string? password = null;
        string? upstream = null;
        bool force = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--ssid":
                    if (!TryTakeValue(args, ref i, out ssid)) return UsageError("--ssid necesita un valor.");
                    break;
                case "--pass":
                    if (!TryTakeValue(args, ref i, out password)) return UsageError("--pass necesita un valor.");
                    break;
                case "--upstream":
                    if (!TryTakeValue(args, ref i, out upstream)) return UsageError("--upstream necesita un valor.");
                    break;
                case "--force":
                    force = true;
                    break;
                case "--help" or "-h":
                    PrintUsage();
                    return 0;
                default:
                    return UsageError($"Opción no reconocida: {args[i]}");
            }
        }

        // Base: ajustes guardados; las opciones de la línea de comandos mandan.
        var settings = SettingsStore.Load();
        if (ssid is not null) settings.Ssid = ssid;
        if (password is not null) settings.Password = password;
        if (upstream is not null) settings.UpstreamConnectionName = upstream;

        if (HotspotValidation.ValidateSsid(settings.Ssid) is { } ssidError)
        {
            Console.Error.WriteLine($"Error: {ssidError}");
            return 1;
        }

        if (HotspotValidation.ValidatePassword(settings.Password) is { } passwordError)
        {
            Console.Error.WriteLine($"Error: {passwordError}");
            return 1;
        }

        var logger = new HotspotLogger();
        using var engine = new HotspotEngine(logger);

        bool stopRequestedByUser = false;
        engine.StateChanged += (_, state) =>
            Console.WriteLine($"Estado: {StateText(state)}");
        engine.WarningRaised += (_, warning) =>
            Console.WriteLine(warning.IsBlocking
                ? $"Aviso [bloqueante]: {warning.Message}"
                : $"Aviso: {warning.Message}");
        engine.ClientSeen += (_, client) =>
            Console.WriteLine($"Cliente conectado: {DescribeClient(client)}");

        Console.CancelKeyPress += (_, e) =>
        {
            // No matar el proceso: detener limpiamente en el bucle principal.
            e.Cancel = true;
            stopRequestedByUser = true;
        };

        Console.WriteLine($"Iniciando hotspot «{settings.Ssid}»" +
            (settings.UpstreamConnectionName is { } up ? $" compartiendo «{up}»…" : "…"));

        await engine.StartAsync(settings, new StartOptions { ForceSubnetConflict = force });

        Console.WriteLine("Hotspot activo. Pulsa Enter o Ctrl+C para detenerlo; " +
                          "también puedes ejecutar «ohctl stop» desde otra consola.");

        // Primer plano hasta que el usuario detenga (Enter/Ctrl+C) o el
        // motor se detenga solo (petición de parada de otro proceso).
        while (engine.State is HotspotState.Activo or HotspotState.Arrancando
               or HotspotState.Deteniendo)
        {
            if (stopRequestedByUser)
                break;

            if (!Console.IsInputRedirected && Console.KeyAvailable)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                    break;
            }

            await Task.Delay(250);
        }

        if (engine.State == HotspotState.Error)
        {
            Console.Error.WriteLine("El hotspot se detuvo con un error. " +
                                    $"Revisa el registro: {logger.LogFilePath}");
            return 1;
        }

        if (engine.State != HotspotState.Detenido)
        {
            Console.WriteLine("Deteniendo el hotspot…");
            await engine.StopAsync();
        }

        Console.WriteLine("Hotspot detenido.");
        return 0;
    }

    // ------------------------------------------------------------------
    // stop
    // ------------------------------------------------------------------

    private static async Task<int> StopAsync(string[] args)
    {
        if (args.Length > 0)
            return args[0] is "--help" or "-h" ? Help([]) : UsageError($"Opción no reconocida: {args[0]}");

        var runtime = RuntimeStateStore.TryRead();
        if (runtime is null)
        {
            // Sin hotspot en marcha: código 1 (no había nada que detener).
            Console.WriteLine("No hay ningún hotspot en marcha.");
            return 1;
        }

        Console.WriteLine($"Pidiendo la parada del hotspot «{runtime.Ssid}» " +
                          $"(proceso {runtime.ProcessId})…");
        RuntimeStateStore.RequestStop();

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (RuntimeStateStore.TryRead() is null)
            {
                Console.WriteLine("Hotspot detenido.");
                return 0;
            }
            await Task.Delay(500);
        }

        Console.Error.WriteLine("El hotspot no se detuvo en 15 segundos. " +
                                "Puede que el proceso que lo mantiene esté bloqueado.");
        return 1;
    }

    // ------------------------------------------------------------------
    // status
    // ------------------------------------------------------------------

    private static int Status(string[] args)
    {
        if (args.Length > 0)
            return args[0] is "--help" or "-h" ? Help([]) : UsageError($"Opción no reconocida: {args[0]}");

        var runtime = RuntimeStateStore.TryRead();
        if (runtime is null)
        {
            Console.WriteLine("Estado: detenido (no hay ningún hotspot en marcha).");
        }
        else
        {
            Console.WriteLine($"Estado: en marcha ({runtime.State}).");
            Console.WriteLine($"  Red (SSID):        {runtime.Ssid}");
            Console.WriteLine($"  Conexión a compartir: {runtime.UpstreamConnectionName ?? "—"}");
            Console.WriteLine($"  Adaptador del hotspot: {runtime.DownstreamConnectionName ?? "—"}");
            Console.WriteLine($"  Desde:             {runtime.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            Console.WriteLine($"  Proceso:           {runtime.ProcessId}");
        }

        var logger = new HotspotLogger();
        using var engine = new HotspotEngine(logger);

        Console.WriteLine();
        Console.WriteLine("Conexiones disponibles:");
        var connections = engine.ListConnections();
        if (connections.Count == 0)
        {
            Console.WriteLine("  (ninguna)");
        }
        else
        {
            foreach (var c in connections
                         .OrderByDescending(c => c.IsUpstreamCandidate)
                         .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var marks = new List<string>();
                if (c.IsUpstreamCandidate) marks.Add("candidata a compartir");
                if (c.IsWiFiDirectVirtual) marks.Add("adaptador virtual Wi-Fi Direct");
                if (c.SharingEnabled) marks.Add("compartida (ICS activo)");

                Console.WriteLine($"  - {c.Name} — {c.DeviceName} [{c.StatusText}]" +
                                  (marks.Count > 0 ? $" ({string.Join(", ", marks)})" : ""));
                if (c.IPv4Addresses.Count > 0)
                    Console.WriteLine($"      IPv4: {string.Join(", ", c.IPv4Addresses)}");
                if (c.IPv4Gateways.Count > 0)
                    Console.WriteLine($"      Puerta de enlace: {string.Join(", ", c.IPv4Gateways)}");
            }
        }

        string? upstreamForDiagnostics =
            runtime?.UpstreamConnectionName ?? SettingsStore.Load().UpstreamConnectionName;
        var warnings = engine.CheckDiagnostics(upstreamForDiagnostics);

        Console.WriteLine();
        if (warnings.Count == 0)
        {
            Console.WriteLine("Diagnóstico: sin avisos.");
        }
        else
        {
            Console.WriteLine("Diagnóstico:");
            foreach (var warning in warnings)
                Console.WriteLine(warning.IsBlocking
                    ? $"  - [Bloqueante] {warning.Message}"
                    : $"  - {warning.Message}");
        }

        Console.WriteLine();
        Console.WriteLine($"Registro de actividad: {logger.LogFilePath}");
        return 0;
    }

    // ------------------------------------------------------------------
    // clients
    // ------------------------------------------------------------------

    private static int Clients(string[] args)
    {
        if (args.Length > 0)
            return args[0] is "--help" or "-h" ? Help([]) : UsageError($"Opción no reconocida: {args[0]}");

        var runtime = RuntimeStateStore.TryRead();
        if (runtime is null)
        {
            // Sin hotspot activo no hay clientes que listar: código 1.
            Console.WriteLine("El hotspot no está activo; no hay clientes que listar.");
            return 1;
        }

        var logger = new HotspotLogger();
        using var engine = new HotspotEngine(logger);
        var clients = engine.GetClients();

        if (clients.Count == 0)
        {
            Console.WriteLine($"Hotspot «{runtime.Ssid}» activo, sin clientes conectados todavía.");
            return 0;
        }

        Console.WriteLine($"Clientes del hotspot «{runtime.Ssid}» ({clients.Count}):");
        foreach (var client in clients.OrderBy(c => c.FirstSeen))
        {
            Console.WriteLine($"  - {DescribeClient(client)}" +
                              $" · desde las {client.FirstSeen.ToLocalTime():HH:mm:ss}" +
                              $" · visto por última vez a las {client.LastSeen.ToLocalTime():HH:mm:ss}");
        }
        return 0;
    }

    // ------------------------------------------------------------------
    // Ayuda y utilidades
    // ------------------------------------------------------------------

    private static int Help(string[] args)
    {
        PrintUsage();
        return 0;
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Comando no reconocido: {command}");
        PrintUsage();
        return 2;
    }

    private static int UsageError(string message)
    {
        Console.Error.WriteLine($"Uso incorrecto: {message}");
        Console.Error.WriteLine("Ejecuta «ohctl help» para ver el uso.");
        return 2;
    }

    private static bool TryTakeValue(string[] args, ref int index, out string? value)
    {
        if (index + 1 >= args.Length)
        {
            value = null;
            return false;
        }
        value = args[++index];
        return true;
    }

    private static string StateText(HotspotState state) => state switch
    {
        HotspotState.Detenido => "detenido",
        HotspotState.Arrancando => "arrancando",
        HotspotState.Activo => "activo",
        HotspotState.Deteniendo => "deteniendo",
        HotspotState.Error => "error",
        _ => state.ToString(),
    };

    private static string DescribeClient(HotspotClient client)
    {
        string text = client.MacAddress;
        if (!string.IsNullOrWhiteSpace(client.IpAddress))
            text += $" ({client.IpAddress})";
        if (!string.IsNullOrWhiteSpace(client.Name))
            text += $" — {client.Name}";
        return text;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            ohctl — control por consola de Open Hotspot

            Uso:
              ohctl start [--ssid NOMBRE] [--pass CLAVE] [--upstream "Conexión"] [--force]
              ohctl stop
              ohctl status
              ohctl clients
              ohctl help

            Comandos:
              start     Inicia el hotspot y se queda en primer plano hasta que
                        pulses Enter o Ctrl+C, o hasta que otro proceso pida
                        la parada con «ohctl stop». Sin opciones usa los
                        ajustes guardados; las opciones tienen prioridad.
                        --force  Continúa aunque haya conflicto de subred.
              stop      Pide la parada del hotspot en marcha y espera a que
                        se detenga (máximo 15 segundos). Si no hay ninguno
                        en marcha, lo indica y sale con código 1.
              status    Muestra si el hotspot está en marcha, las conexiones
                        disponibles y los avisos de diagnóstico.
              clients   Lista los clientes conectados. Si el hotspot no está
                        activo, lo indica y sale con código 1.
              help      Muestra esta ayuda.

            Códigos de salida: 0 correcto, 1 error de ejecución, 2 uso incorrecto.
            Nota: iniciar o detener el hotspot puede requerir una consola con
            permisos de administrador.
            """);
    }
}
