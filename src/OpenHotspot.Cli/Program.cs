// ohctl — control por consola de Open Hotspot (fase 2, bloque 2).
//
// Modo de operación: si el servicio Windows OpenHotspot responde por IPC,
// los comandos van contra el servicio y no hace falta administrador
// (start ya no se queda en primer plano: el hotspot vive en el servicio).
// Si el servicio no está instalado o está detenido, se cae al modo
// directo de la fase 1 (motor en este proceso; start en primer plano,
// requiere administrador). Cada comando imprime qué modo usó.
//
//   --service  fuerza IPC: si el servicio no responde, error (sin fallback)
//   --direct   fuerza el modo directo aunque el servicio responda
//
// Si el servicio consta en marcha pero no responde, hay acceso denegado o
// el pipe lo atiende otro proceso, NO se cae en silencio al modo directo:
// se informa del problema (podría haber un hotspot del servicio en marcha
// con el que el modo directo chocaría).
//
// Códigos de salida:
//   0  correcto
//   1  error de ejecución, incluido stop/clients sin hotspot en marcha y
//      diagnostics con errores bloqueantes
//   2  uso incorrecto (comando u opción no reconocidos, falta un valor;
//      también ejecutar ohctl sin argumentos)

using System.Diagnostics;
using System.Text;
using OpenHotspot.Core;

namespace OpenHotspot.Cli;

internal static class Program
{
    private enum ModePreference
    {
        Auto,
        Servicio,
        Directo,
    }

    /// <summary>Modo ya resuelto para un comando.</summary>
    private sealed record ResolvedMode(
        bool UseService, HotspotIpcClient? Client, IpcPingResult? Ping);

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
                "status" => await StatusAsync(rest),
                "clients" => await ClientsAsync(rest),
                "diagnostics" => await DiagnosticsAsync(rest),
                "rename" => await RenameAsync(rest),
                "mode" => await ModeAsync(rest),
                "dns" => await DnsAsync(rest),
                "nat" => await NatAsync(rest),
                "upnp" => await UpnpAsync(rest),
                "rollback-ics" => await RollbackIcsAsync(rest),
                "leases" => await LeasesAsync(rest),
                "reserve" => await ReserveAsync(rest),
                "unreserve" => await UnreserveAsync(rest),
                "qr" => await QrAsync(rest),
                "help" or "--help" or "-h" or "/?" => Help(),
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
    // Resolución de modo (servicio IPC o directo)
    // ------------------------------------------------------------------

    /// <summary>
    /// Extrae --direct/--service de los argumentos de un comando.
    /// Devuelve false si aparecen ambos (uso incorrecto).
    /// </summary>
    private static bool TryExtractModeFlags(
        string[] args, out ModePreference preference, out string[] rest)
    {
        preference = ModePreference.Auto;
        var remaining = new List<string>();
        foreach (string arg in args)
        {
            if (arg == "--direct" || arg == "--service")
            {
                ModePreference requested = arg == "--direct"
                    ? ModePreference.Directo
                    : ModePreference.Servicio;
                if (preference != ModePreference.Auto && preference != requested)
                {
                    rest = [];
                    return false;
                }
                preference = requested;
            }
            else
            {
                remaining.Add(arg);
            }
        }
        rest = remaining.ToArray();
        return true;
    }

    /// <summary>
    /// Decide el modo e imprime la línea «Modo: ...». Lanza
    /// HotspotException si se forzó --service y no responde, o si el
    /// servicio está en un estado anómalo (no responde / sin acceso /
    /// suplantación) en el que no es seguro caer al modo directo.
    /// </summary>
    private static async Task<ResolvedMode> ResolveModeAsync(ModePreference preference)
    {
        if (preference == ModePreference.Directo)
        {
            Console.WriteLine(
                "Modo: directo (motor en este proceso; iniciar/detener puede " +
                "requerir una consola de administrador).");
            return new ResolvedMode(false, null, null);
        }

        var probeClient = new HotspotIpcClient(new HotspotIpcClientOptions
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
            DefaultTimeout = TimeSpan.FromSeconds(5),
        });
        try
        {
            IpcPingResult ping = await probeClient.PingAsync();
            Console.WriteLine(
                "Modo: servicio Open Hotspot por IPC (sin administrador" +
                (string.IsNullOrWhiteSpace(ping.ServiceVersion)
                    ? ")."
                    : $"; servicio v{ping.ServiceVersion})."));
            return new ResolvedMode(true, new HotspotIpcClient(), ping);
        }
        catch (HotspotException ex)
        {
            bool canFallback = preference == ModePreference.Auto
                && ex.Code is "ServiceNotInstalled" or "ServiceNotRunning";
            if (!canFallback)
                throw;

            string reason = ex.Code == "ServiceNotInstalled"
                ? "no está instalado"
                : "está detenido";
            Console.WriteLine(
                $"Modo: directo (el servicio Open Hotspot {reason}; motor en " +
                "este proceso, puede requerir administrador).");
            Console.WriteLine(
                "Consejo: con el servicio instalado, ohctl controla el " +
                "hotspot sin administrador y «start» no se queda en primer " +
                "plano. Guía de instalación: docs\\FASE2.md.");
            return new ResolvedMode(false, null, null);
        }
    }

    /// <summary>
    /// Estado en caliente de un hotspot cuyo proceso dueño sigue vivo
    /// (app en modo directo, ohctl start en primer plano o el servicio).
    /// Null si no consta ninguno o el archivo quedó huérfano.
    /// </summary>
    private static HotspotRuntimeState? LiveRuntimeState()
    {
        HotspotRuntimeState? runtime = RuntimeStateStore.TryRead();
        if (runtime is null)
            return null;
        try
        {
            using Process process = Process.GetProcessById(runtime.ProcessId);
            if (process.HasExited)
                return null;
            string name = process.ProcessName;
            bool ours = name.StartsWith("OpenHotspot", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "ohctl", StringComparison.OrdinalIgnoreCase);
            return ours ? runtime : null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------
    // start
    // ------------------------------------------------------------------

    private static async Task<int> StartAsync(string[] args)
    {
        if (!TryExtractModeFlags(args, out ModePreference preference, out string[] rest))
            return UsageError("No puedes usar --direct y --service a la vez.");

        string? ssid = null;
        string? password = null;
        string? upstream = null;
        string? networkModeText = null;
        bool force = false;

        for (int i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--ssid":
                    if (!TryTakeValue(rest, ref i, out ssid)) return UsageError("--ssid necesita un valor.");
                    break;
                case "--pass":
                    if (!TryTakeValue(rest, ref i, out password)) return UsageError("--pass necesita un valor.");
                    break;
                case "--upstream":
                    if (!TryTakeValue(rest, ref i, out upstream)) return UsageError("--upstream necesita un valor.");
                    break;
                case "--mode":
                    if (!TryTakeValue(rest, ref i, out networkModeText)) return UsageError("--mode necesita un valor (ics u own).");
                    break;
                case "--force":
                    force = true;
                    break;
                case "--help" or "-h":
                    PrintUsage();
                    return 0;
                default:
                    return UsageError($"Opción no reconocida: {rest[i]}");
            }
        }

        if (ssid is not null && HotspotValidation.ValidateSsid(ssid) is { } ssidError)
        {
            Console.Error.WriteLine($"Error: {ssidError}");
            return 1;
        }
        if (password is not null
            && HotspotValidation.ValidatePassword(password) is { } passwordError)
        {
            Console.Error.WriteLine($"Error: {passwordError}");
            return 1;
        }

        NetworkMode? networkMode = null;
        if (networkModeText is not null)
        {
            networkMode = ParseNetworkMode(networkModeText);
            if (networkMode is null)
                return UsageError($"Modo de red no reconocido: {networkModeText}. Usa «ics» u «own».");
        }

        ResolvedMode mode = await ResolveModeAsync(preference);
        return mode.UseService
            ? await StartViaServiceAsync(mode, ssid, password, upstream, force, networkMode)
            : await StartDirectAsync(preference, ssid, password, upstream, force, networkMode);
    }

    private static async Task<int> StartViaServiceAsync(
        ResolvedMode mode, string? ssid, string? password, string? upstream, bool force,
        NetworkMode? networkMode = null)
    {
        // Un hotspot en modo directo (app elevada u ohctl en primer plano)
        // chocaría con el del servicio: avisar antes de tocar nada.
        HotspotRuntimeState? runtime = LiveRuntimeState();
        if (runtime is not null && runtime.ProcessId != mode.Ping?.ProcessId)
        {
            Console.Error.WriteLine(
                $"Error: ya hay un hotspot en marcha en modo directo (red " +
                $"«{runtime.Ssid}», proceso {runtime.ProcessId}). Deténlo " +
                "desde esa aplicación/consola o con «ohctl stop --direct» " +
                "antes de arrancar el del servicio.");
            return 1;
        }

        Console.WriteLine("Iniciando el hotspot en el servicio…");
        HotspotStatusSnapshot snapshot = await mode.Client!.StartAsync(new IpcStartParams
        {
            Ssid = ssid,
            Password = password,
            UpstreamConnectionName = upstream,
            ForceSubnetConflict = force,
            NetworkMode = networkMode,
        });

        PrintSnapshot(snapshot);
        Console.WriteLine(
            "El hotspot queda en marcha en el servicio: cerrar esta consola " +
            "no lo apaga. Deténlo con «ohctl stop».");
        return 0;
    }

    private static async Task<int> StartDirectAsync(
        ModePreference preference, string? ssid, string? password,
        string? upstream, bool force, NetworkMode? networkMode = null)
    {
        if (LiveRuntimeState() is { } runtime)
        {
            Console.Error.WriteLine(
                $"Error: ya hay un hotspot en marcha (red «{runtime.Ssid}», " +
                $"proceso {runtime.ProcessId}). Deténlo antes de iniciar otro.");
            return 1;
        }

        // Si se forzó --direct pero el servicio tiene el hotspot activo,
        // arrancar otro en directo chocaría: comprobarlo y avisar.
        if (preference == ModePreference.Directo
            && await ServiceHotspotActiveAsync() is { } activeSnapshot)
        {
            Console.Error.WriteLine(
                $"Error: el servicio Open Hotspot ya tiene el hotspot activo " +
                $"(red «{activeSnapshot.Ssid}»). Deténlo con «ohctl stop» " +
                "antes de usar el modo directo.");
            return 1;
        }

        // Base: ajustes guardados; las opciones de la línea de comandos mandan.
        // B-07: Load devuelve una copia en memoria; se aplican las
        // opciones y se valida TODO sobre esa copia antes de guardar
        // nada. Antes se guardaba antes de validar SSID/clave, así
        // que un arranque rechazado persistía la configuración
        // inválida (la de las opciones o la ya guardada).
        var settings = SettingsStore.Load();
        if (ssid is not null) settings.Ssid = ssid;
        if (password is not null) settings.Password = password;
        if (upstream is not null) settings.UpstreamConnectionName = upstream;
        if (networkMode is { } wantedMode) settings.NetworkMode = wantedMode;
        HotspotValidation.NormalizeOwnNetwork(settings);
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
        if (settings.NetworkMode == NetworkMode.OwnNetwork
            && HotspotValidation.ValidateOwnNetwork(settings) is { } ownError)
        {
            Console.Error.WriteLine($"Error: {ownError}");
            return 1;
        }
        bool settingsChanged = ssid is not null || password is not null
            || upstream is not null || networkMode is not null;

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
            Console.WriteLine($"Cliente conectado: {DescribeClientShort(client)}");

        Console.CancelKeyPress += (_, e) =>
        {
            // No matar el proceso: detener limpiamente en el bucle principal.
            e.Cancel = true;
            stopRequestedByUser = true;
        };

        Console.WriteLine($"Iniciando hotspot «{settings.Ssid}»" +
            (settings.UpstreamConnectionName is { } up ? $" compartiendo «{up}»…" : "…"));

        await engine.StartAsync(settings, new StartOptions { ForceSubnetConflict = force });

        // B-07: guardar solo tras arrancar bien. El motor recibe los
        // ajustes en memoria y no lee settings.json al arrancar, así
        // que no hace falta persistir antes; si el arranque falla,
        // la configuración guardada queda como estaba. Si guardar
        // falla con el hotspot ya activo, se avisa pero no se tumba
        // la sesión que funciona.
        if (settingsChanged)
        {
            try
            {
                SettingsStore.Save(settings);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(
                    $"Aviso: el hotspot arrancó pero no se pudieron " +
                    $"guardar los ajustes ({ex.Message}); la próxima " +
                    "vez se usarán los anteriores.");
            }
        }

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
                ConsoleKeyInfo key = Console.ReadKey(intercept: true);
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

    /// <summary>Snapshot si el servicio responde y su hotspot está activo.</summary>
    private static async Task<HotspotStatusSnapshot?> ServiceHotspotActiveAsync()
    {
        try
        {
            var client = new HotspotIpcClient(new HotspotIpcClientOptions
            {
                ConnectTimeout = TimeSpan.FromSeconds(2),
                DefaultTimeout = TimeSpan.FromSeconds(5),
            });
            HotspotStatusSnapshot snapshot = await client.GetStatusAsync();
            return snapshot.State is HotspotState.Activo or HotspotState.Arrancando
                ? snapshot
                : null;
        }
        catch (HotspotException)
        {
            return null; // sin servicio utilizable: el modo directo manda
        }
    }

    // ------------------------------------------------------------------
    // stop
    // ------------------------------------------------------------------

    private static async Task<int> StopAsync(string[] args)
    {
        if (!TryExtractModeFlags(args, out ModePreference preference, out string[] rest))
            return UsageError("No puedes usar --direct y --service a la vez.");
        if (rest.Length > 0)
            return rest[0] is "--help" or "-h"
                ? Help()
                : UsageError($"Opción no reconocida: {rest[0]}");

        ResolvedMode mode = await ResolveModeAsync(preference);
        if (mode.UseService)
        {
            HotspotStatusSnapshot snapshot = await mode.Client!.GetStatusAsync();
            if (snapshot.State == HotspotState.Detenido)
            {
                if (LiveRuntimeState() is { } runtime
                    && runtime.ProcessId != mode.Ping?.ProcessId)
                {
                    Console.WriteLine(
                        $"El hotspot del servicio está detenido, pero hay uno " +
                        $"en modo directo (red «{runtime.Ssid}», proceso " +
                        $"{runtime.ProcessId}). Deténlo desde esa aplicación o " +
                        "con «ohctl stop --direct».");
                    return 1;
                }
                Console.WriteLine("No hay ningún hotspot en marcha.");
                return 1;
            }

            Console.WriteLine($"Deteniendo el hotspot «{snapshot.Ssid}» del servicio…");
            HotspotStatusSnapshot stopped = await mode.Client.StopAsync();
            PrintSnapshot(stopped);
            Console.WriteLine("Hotspot detenido.");
            return 0;
        }

        // Modo directo (fase 1): pedir la parada al proceso dueño y esperar.
        HotspotRuntimeState? directRuntime = LiveRuntimeState();
        if (directRuntime is null)
        {
            Console.WriteLine("No hay ningún hotspot en marcha.");
            return 1;
        }

        WindowsServiceStatus service = WindowsServiceInfo.Query();
        if (service.IsRunning && service.ProcessId == directRuntime.ProcessId)
        {
            Console.WriteLine(
                "Ese hotspot lo aloja el servicio Open Hotspot, no un proceso " +
                "en modo directo. Deténlo con «ohctl stop» (sin --direct).");
            return 1;
        }

        Console.WriteLine($"Pidiendo la parada del hotspot «{directRuntime.Ssid}» " +
                          $"(proceso {directRuntime.ProcessId})…");
        RuntimeStateStore.RequestStop();

        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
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

    private static async Task<int> StatusAsync(string[] args)
    {
        if (!TryExtractModeFlags(args, out ModePreference preference, out string[] rest))
            return UsageError("No puedes usar --direct y --service a la vez.");
        if (rest.Length > 0)
            return rest[0] is "--help" or "-h"
                ? Help()
                : UsageError($"Opción no reconocida: {rest[0]}");

        ResolvedMode mode = await ResolveModeAsync(preference);
        var logger = new HotspotLogger();

        if (mode.UseService)
        {
            HotspotStatusSnapshot snapshot = await mode.Client!.GetStatusAsync();
            PrintSnapshot(snapshot);

            if (LiveRuntimeState() is { } runtime
                && runtime.ProcessId != mode.Ping?.ProcessId)
            {
                Console.WriteLine(
                    $"Nota: también consta un hotspot en modo directo (red " +
                    $"«{runtime.Ssid}», proceso {runtime.ProcessId}).");
            }

            Console.WriteLine();
            Console.WriteLine("Conexiones disponibles:");
            PrintConnections(await mode.Client.ListConnectionsAsync());

            Console.WriteLine();
            Console.WriteLine("Diagnóstico:");
            IpcDiagnosticsResult diagnostics =
                await mode.Client.GetDiagnosticsAsync(snapshot.UpstreamConnectionName);
            PrintChecks(diagnostics.Checks);
        }
        else
        {
            HotspotRuntimeState? runtime = LiveRuntimeState();
            if (runtime is null)
            {
                Console.WriteLine("Estado: detenido (no hay ningún hotspot en marcha).");
            }
            else
            {
                Console.WriteLine($"Estado: en marcha ({runtime.State}).");
                Console.WriteLine($"  Red (SSID):            {runtime.Ssid}");
                Console.WriteLine($"  Conexión a compartir:  {runtime.UpstreamConnectionName ?? "—"}");
                Console.WriteLine($"  Adaptador del hotspot: {runtime.DownstreamConnectionName ?? "—"}");
                Console.WriteLine($"  Modo de red:           {(runtime.NetworkMode == "OwnNetwork" ? "red propia (experimental)" : "ICS de Windows (estable)")}" +
                                  (runtime.GatewayAddress is not null
                                      ? $" (gateway {runtime.GatewayAddress})"
                                      : ""));
                Console.WriteLine($"  Desde:                 {runtime.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                Console.WriteLine($"  Proceso:               {runtime.ProcessId}");
            }

            using var engine = new HotspotEngine(logger);
            Console.WriteLine();
            Console.WriteLine("Conexiones disponibles:");
            PrintConnections(engine.ListConnections());

            string? upstreamForDiagnostics =
                runtime?.UpstreamConnectionName ?? SettingsStore.Load().UpstreamConnectionName;
            Console.WriteLine();
            Console.WriteLine("Diagnóstico:");
            PrintChecks(engine.RunDiagnostics(upstreamForDiagnostics));
        }

        Console.WriteLine();
        Console.WriteLine($"Registro de actividad: {logger.LogFilePath}");
        return 0;
    }

    // ------------------------------------------------------------------
    // clients
    // ------------------------------------------------------------------

    private static async Task<int> ClientsAsync(string[] args)
    {
        if (!TryExtractModeFlags(args, out ModePreference preference, out string[] rest))
            return UsageError("No puedes usar --direct y --service a la vez.");

        bool includeHistory = false;
        foreach (string arg in rest)
        {
            switch (arg)
            {
                case "--history":
                    includeHistory = true;
                    break;
                case "--help" or "-h":
                    PrintUsage();
                    return 0;
                default:
                    return UsageError($"Opción no reconocida: {arg}");
            }
        }

        ResolvedMode mode = await ResolveModeAsync(preference);
        DateTimeOffset now = DateTimeOffset.Now;

        if (mode.UseService)
        {
            IpcClientsResult result = await mode.Client!.GetClientsAsync(includeHistory);
            if (!result.HotspotActive && !includeHistory)
            {
                Console.WriteLine(
                    "El hotspot no está activo; no hay clientes que listar. " +
                    "Usa «ohctl clients --history» para ver el historial.");
                return 1;
            }
            PrintClients(result.Clients, now, includeHistory, result.HotspotActive);
            return 0;
        }

        // Modo directo: ohctl no aloja el motor, así que la lista sale del
        // historial persistente que actualiza el proceso dueño del hotspot
        // (app elevada u ohctl start). «Conectado» es aproximado: visto en
        // el historial hace menos de 2 minutos. En modo servicio la lista
        // es en vivo desde el propio motor.
        HotspotRuntimeState? runtime = LiveRuntimeState();
        if (runtime is null && !includeHistory)
        {
            Console.WriteLine(
                "El hotspot no está activo; no hay clientes que listar. " +
                "Usa «ohctl clients --history» para ver el historial.");
            return 1;
        }

        var logger = new HotspotLogger();
        using var engine = new HotspotEngine(logger);
        IReadOnlyList<HotspotClient> history = engine.GetClientHistory();

        List<HotspotClient> clients;
        if (includeHistory)
        {
            clients = history.ToList();
        }
        else
        {
            // Sesión actual del proceso dueño: vistos desde que arrancó.
            clients = history
                .Where(c => (c.HistoryLastSeen ?? c.LastSeen) >= runtime!.StartedAt.AddMinutes(-1))
                .ToList();
        }

        // Recalcular «conectado» aproximado para la presentación.
        clients = clients
            .Select(c => c with
            {
                IsConnected = runtime is not null
                    && now - (c.HistoryLastSeen ?? c.LastSeen) <= TimeSpan.FromMinutes(2),
            })
            .ToList();

        PrintClients(clients, now, includeHistory, runtime is not null);
        if (runtime is not null)
        {
            Console.WriteLine(
                "Nota: en modo directo la lista viene del historial que " +
                "actualiza el proceso dueño del hotspot; puede tardar unos " +
                "segundos en reflejar altas y bajas. Con el servicio es en vivo.");
        }
        return 0;
    }

    private static void PrintClients(
        IReadOnlyList<HotspotClient> clients, DateTimeOffset now,
        bool includeHistory, bool hotspotActive)
    {
        if (clients.Count == 0)
        {
            Console.WriteLine(includeHistory
                ? "El historial de clientes está vacío: todavía no se ha " +
                  "conectado ningún dispositivo."
                : "Hotspot activo, sin clientes conectados todavía.");
            return;
        }

        int connected = clients.Count(c => c.IsConnected);
        Console.WriteLine(includeHistory
            ? $"Clientes conocidos ({clients.Count}, {connected} conectado(s) ahora):"
            : $"Clientes de la sesión ({clients.Count}, {connected} conectado(s) ahora):");

        foreach (HotspotClient client in clients
                     .OrderByDescending(c => c.IsConnected)
                     .ThenBy(c => c.ConnectedSince ?? c.FirstSeen)
                     .ThenByDescending(c => c.HistoryLastSeen ?? c.LastSeen))
        {
            Console.WriteLine($"  - {DescribeClientShort(client)}");
            Console.WriteLine($"      {DescribeClientStatus(client, now)}");
        }
    }

    // ------------------------------------------------------------------
    // diagnostics
    // ------------------------------------------------------------------

    private static async Task<int> DiagnosticsAsync(string[] args)
    {
        if (!TryExtractModeFlags(args, out ModePreference preference, out string[] rest))
            return UsageError("No puedes usar --direct y --service a la vez.");

        string? upstream = null;
        for (int i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--upstream":
                    if (!TryTakeValue(rest, ref i, out upstream))
                        return UsageError("--upstream necesita un valor.");
                    break;
                case "--help" or "-h":
                    PrintUsage();
                    return 0;
                default:
                    return UsageError($"Opción no reconocida: {rest[i]}");
            }
        }

        ResolvedMode mode = await ResolveModeAsync(preference);
        IReadOnlyList<DiagnosticCheck> checks;
        if (mode.UseService)
        {
            IpcDiagnosticsResult result = await mode.Client!.GetDiagnosticsAsync(upstream);
            checks = result.Checks;
        }
        else
        {
            var logger = new HotspotLogger();
            using var engine = new HotspotEngine(logger);
            HotspotSettings diagSettings = SettingsStore.Load();
            checks = engine.RunDiagnostics(
                upstream ?? diagSettings.UpstreamConnectionName,
                settings: diagSettings);
        }

        int errors = PrintChecks(checks);
        Console.WriteLine();
        Console.WriteLine(errors > 0
            ? $"Resultado: {errors} error(es) bloqueante(s). Resuélvelos antes de iniciar el hotspot."
            : "Resultado: sin errores bloqueantes.");
        // Código 1 si hay errores bloqueantes: útil para scripts.
        return errors > 0 ? 1 : 0;
    }

    // ------------------------------------------------------------------
    // rename
    // ------------------------------------------------------------------

    private static async Task<int> RenameAsync(string[] args)
    {
        // Sintaxis: rename [--direct|--service] MAC [NOMBRE... | --clear]
        // El nombre puede ir sin comillas (se unen las palabras).
        var preference = ModePreference.Auto;
        int index = 0;
        while (index < args.Length && args[index] is "--direct" or "--service")
        {
            ModePreference requested = args[index] == "--direct"
                ? ModePreference.Directo
                : ModePreference.Servicio;
            if (preference != ModePreference.Auto && preference != requested)
                return UsageError("No puedes usar --direct y --service a la vez.");
            preference = requested;
            index++;
        }

        if (index < args.Length && args[index] is "--help" or "-h")
        {
            PrintUsage();
            return 0;
        }
        if (index >= args.Length)
            return UsageError("rename necesita la MAC del cliente: ohctl rename AA:BB:CC:DD:EE:FF \"Nombre\"");

        string mac = args[index++];
        string[] nameParts = args[index..];
        string? name;
        if (nameParts.Length == 1 && nameParts[0] == "--clear")
        {
            name = null;
        }
        else if (nameParts.Length == 0)
        {
            return UsageError(
                "rename necesita el nombre nuevo (o --clear para quitarlo): " +
                "ohctl rename AA:BB:CC:DD:EE:FF \"Nombre\"");
        }
        else
        {
            name = string.Join(" ", nameParts).Trim();
            if (name.Length == 0)
                name = null;
        }

        if (MacAddressInfo.Normalize(mac) is null)
        {
            Console.Error.WriteLine(
                $"Error: «{mac}» no es una dirección MAC válida. Usa el formato " +
                "AA:BB:CC:DD:EE:FF tal como aparece en «ohctl clients».");
            return 1;
        }

        ResolvedMode mode = await ResolveModeAsync(preference);
        HotspotClient client;
        if (mode.UseService)
        {
            client = await mode.Client!.RenameClientAsync(mac, name);
        }
        else
        {
            var logger = new HotspotLogger();
            using var engine = new HotspotEngine(logger);
            client = engine.RenameClient(mac, name);
            if (LiveRuntimeState() is not null)
            {
                Console.WriteLine(
                    "Aviso: hay un hotspot en marcha en modo directo en otro " +
                    "proceso; si ese proceso guarda su historial después, " +
                    "podría pisar este nombre. Para evitarlo, renombra desde " +
                    "esa aplicación o con el servicio en marcha.");
            }
        }

        Console.WriteLine(name is null
            ? $"Nombre personalizado retirado para {client.MacAddress}."
            : $"Cliente {client.MacAddress} renombrado a «{name}».");
        Console.WriteLine($"  - {DescribeClientShort(client)}");
        return 0;
    }

    // ------------------------------------------------------------------
    // mode / dns / leases / reserve / unreserve (red propia)
    // ------------------------------------------------------------------

    private static NetworkMode? ParseNetworkMode(string text) =>
        text.ToLowerInvariant() switch
        {
            "ics" => NetworkMode.Ics,
            "own" or "ownnetwork" or "red-propia" or "propia" =>
                NetworkMode.OwnNetwork,
            _ => null,
        };

    private static string NetworkModeText(NetworkMode mode) => mode switch
    {
        NetworkMode.OwnNetwork => "red propia (experimental)",
        _ => "ICS de Windows (estable)",
    };

    /// <summary>
    /// ohctl mode [ics|own]: sin argumento muestra el modo configurado y
    /// el resumen de red propia; con argumento lo cambia en los ajustes
    /// (con el hotspot detenido; si está en marcha, error accionable).
    /// </summary>
    private static async Task<int> ModeAsync(string[] args)
    {
        if (!TryExtractModeFlags(args, out ModePreference preference, out string[] rest))
            return UsageError("No puedes usar --direct y --service a la vez.");
        if (rest.Length > 1)
            return UsageError("mode acepta como mucho un valor: ics u own.");
        if (rest.Length == 1 && rest[0] is "--help" or "-h")
            return Help();

        NetworkMode? requested = null;
        if (rest.Length == 1)
        {
            requested = ParseNetworkMode(rest[0]);
            if (requested is null)
            {
                return UsageError(
                    $"Modo de red no reconocido: {rest[0]}. Usa «ics» o «own».");
            }
        }

        ResolvedMode mode = await ResolveModeAsync(preference);
        HotspotSettings settings;
        if (mode.UseService)
        {
            settings = await mode.Client!.GetSettingsAsync();
            if (requested is { } wanted && wanted != settings.NetworkMode)
            {
                settings.NetworkMode = wanted;
                settings = await mode.Client.SaveSettingsAsync(settings);
                Console.WriteLine(
                    $"Modo de red cambiado a {NetworkModeText(wanted)}. " +
                    "Se aplicará en el próximo arranque del hotspot.");
            }
        }
        else
        {
            settings = SettingsStore.Load();
            if (requested is { } wanted && wanted != settings.NetworkMode)
            {
                if (LiveRuntimeState() is not null)
                {
                    Console.Error.WriteLine(
                        "Error: hay un hotspot en marcha en modo directo; " +
                        "deténlo antes de cambiar el modo de red.");
                    return 1;
                }
                settings.NetworkMode = wanted;
                HotspotValidation.NormalizeOwnNetwork(settings);
                if (wanted == NetworkMode.OwnNetwork
                    && HotspotValidation.ValidateOwnNetwork(settings) is { } error)
                {
                    Console.Error.WriteLine($"Error: {error}");
                    return 1;
                }
                SettingsStore.Save(settings);
                Console.WriteLine(
                    $"Modo de red cambiado a {NetworkModeText(wanted)}. " +
                    "Se aplicará en el próximo arranque del hotspot.");
            }
        }

        PrintNetworkModeSummary(settings);
        return 0;
    }

    private static void PrintNetworkModeSummary(HotspotSettings settings)
    {
        Console.WriteLine($"Modo de red configurado: {NetworkModeText(settings.NetworkMode)}.");
        if (settings.NetworkMode != NetworkMode.OwnNetwork)
        {
            Console.WriteLine(
                "Activa la red propia experimental con «ohctl mode own» " +
                "(NAT propio con el driver ohfilter 0.4+, o WinNAT; guía en " +
                "docs\\INTEGRACION-NAT.md). Vuelta a ICS en un comando: " +
                "«ohctl rollback-ics».");
            return;
        }
        Console.WriteLine($"  Gateway/subred:     {settings.OwnNetworkGatewayAddress} " +
                          $"({settings.OwnNetworkGatewayAddress[..settings.OwnNetworkGatewayAddress.LastIndexOf('.')]}.0/24)");
        Console.WriteLine($"  Pool DHCP:          {settings.DhcpPoolStart ?? "(auto .100)"} – " +
                          $"{settings.DhcpPoolEnd ?? "(auto .200)"}");
        Console.WriteLine($"  Reservas:           {settings.DhcpReservations.Count}");
        Console.WriteLine($"  DNS upstream:       {(settings.DnsUpstreamAuto ? "automático (el del upstream; reserva 1.1.1.1/8.8.8.8)" : string.Join(", ", settings.DnsUpstreamServers))}");
        Console.WriteLine($"  Bloqueo DNS:        {(settings.DnsBlockingEnabled ? "activado" : "desactivado")}" +
                          $" ({settings.DnsBlockResponse})" +
                          (settings.DnsBlocklistPath is not null
                              ? $", lista «{settings.DnsBlocklistPath}»"
                              : ", sin archivo de lista"));
        Console.WriteLine($"  Dominio local:      {settings.LocalDomain ?? "(ninguno)"}");
        Console.WriteLine($"  UPnP IGD:           {(settings.UpnpEnabled ? "activado" : "desactivado")} (ohctl upnp on|off)");
    }


    /// <summary>
    /// ohctl nat: estadisticas del NAT propio via driver (red propia).
    /// Solo con servicio: en directo viven en el proceso dueno.
    /// </summary>
    private static async Task<int> NatAsync(string[] args)
    {
        if (!TryExtractModeFlags(args, out ModePreference preference, out string[] rest))
            return UsageError("No puedes usar --direct y --service a la vez.");
        if (rest.Length > 0)
            return rest[0] is "--help" or "-h"
                ? Help()
                : UsageError($"Opción no reconocida: {rest[0]}");

        ResolvedMode mode = await ResolveModeAsync(preference);
        if (!mode.UseService)
        {
            Console.WriteLine(
                "En modo directo las estadísticas NAT viven en el proceso dueño " +
                "del hotspot y ohctl no puede leerlas desde fuera. Con el " +
                "servicio en marcha, «ohctl nat» las muestra en vivo; el " +
                "registro del servicio también las resume cada 15 s.");
            return 1;
        }

        OwnNetworkNatStatus status = await mode.Client!.GetNatStatsAsync();
        PrintNatStatus(status);
        return status.Running ? 0 : 1;
    }

    /// <summary>
    /// ohctl upnp [on|off]: sin argumento, estado del IGD y mapeos
    /// pedidos por los clientes. Con on|off, interruptor persistente
    /// aplicado en caliente si la red propia esta activa (off para
    /// SSDP/HTTP, borra mapeos y restaura el rango de consumo; on lo
    /// arranca sobre la misma sesion), para comparar NAT con y sin
    /// UPnP sin reiniciar el hotspot. En modo directo solo persiste
    /// el ajuste: el IGD vive en el proceso dueno.
    /// </summary>
    private static async Task<int> UpnpAsync(string[] args)
    {
        if (!TryExtractModeFlags(args, out ModePreference preference, out string[] rest))
            return UsageError("No puedes usar --direct y --service a la vez.");
        if (rest.Length > 1)
            return UsageError("upnp acepta como mucho un valor: on u off.");
        if (rest.Length == 1 && rest[0] is "--help" or "-h")
            return Help();

        bool? requested = null;
        if (rest.Length == 1)
        {
            requested = rest[0].ToLowerInvariant() switch
            {
                "on" or "activar" or "encender" => true,
                "off" or "desactivar" or "apagar" => false,
                _ => null,
            };
            if (requested is null)
            {
                return UsageError(
                    $"Valor no reconocido: {rest[0]}. Usa «ohctl upnp on» " +
                    "o «ohctl upnp off» (sin argumento muestra el estado).");
            }
        }

        ResolvedMode mode = await ResolveModeAsync(preference);
        if (!mode.UseService)
        {
            HotspotSettings settings = SettingsStore.Load();
            if (requested is { } wantedDirect
                && wantedDirect != settings.UpnpEnabled)
            {
                settings.UpnpEnabled = wantedDirect;
                SettingsStore.Save(settings);
                Console.WriteLine(
                    $"Interruptor UPnP {(wantedDirect ? "activado" : "desactivado")} " +
                    "y guardado. En modo directo se aplicara en el proximo " +
                    "arranque en red propia (con el servicio en marcha, " +
                    "«ohctl upnp on|off» lo aplica en caliente).");
            }
            Console.WriteLine(
                $"Interruptor UPnP configurado: " +
                $"{(settings.UpnpEnabled ? "activado" : "desactivado")}.");
            Console.WriteLine(
                "En modo directo el UPnP vive en el proceso dueño del " +
                "hotspot y ohctl no puede leerlo desde fuera. Con el " +
                "servicio en marcha, «ohctl upnp» lo muestra en vivo.");
            return requested is null ? 1 : 0;
        }

        OwnNetworkUpnpStatus status;
        if (requested is { } wanted)
        {
            HotspotStatusSnapshot snapshot =
                await mode.Client!.GetStatusAsync();
            status = await mode.Client.SetUpnpEnabledAsync(wanted);
            bool ownActive = snapshot.State == HotspotState.Activo
                && snapshot.NetworkMode == NetworkMode.OwnNetwork;
            if (!wanted)
            {
                Console.WriteLine(ownActive
                    ? "UPnP desactivado en caliente: IGD parado, mapeos " +
                      "explicitos borrados y rango de consumo restaurado " +
                      "a 32768-49151. La NAT propia sigue con mapeo " +
                      "endpoint-independent."
                    : "Interruptor UPnP desactivado y guardado; el IGD no " +
                      "arrancara en la proxima sesion en red propia.");
            }
            else if (status.Running)
            {
                Console.WriteLine(
                    "UPnP activado en caliente sobre la sesion en marcha.");
            }
            else if (status.LastError is not null)
            {
                Console.WriteLine(
                    "Interruptor UPnP activado y guardado, pero el IGD no " +
                    $"pudo arrancar ahora: {status.LastError}");
            }
            else
            {
                Console.WriteLine(
                    "Interruptor UPnP activado y guardado; el IGD " +
                    "arrancara con la proxima sesion en red propia.");
            }
        }
        else
        {
            status = await mode.Client!.GetUpnpStatsAsync();
        }
        PrintUpnpStatus(status);
        // Desactivado a proposito no es error; activado pero sin IGD
        // en marcha (hotspot detenido, ICS o fallo) sale con 1, como
        // antes, salvo que el usuario acabara de pedir on y solo
        // quede pendiente del proximo arranque en red propia.
        if (status.Running || !status.Enabled)
            return 0;
        return requested == true && status.LastError is null ? 0 : 1;
    }

    private static void PrintUpnpStatus(OwnNetworkUpnpStatus status)
    {
        if (!status.Enabled)
        {
            Console.WriteLine(
                "UPnP IGD DESACTIVADO por el interruptor " +
                "(«ohctl upnp on» para activarlo). La NAT propia sigue " +
                "con mapeo endpoint-independent.");
        }
        else
        {
            Console.WriteLine(status.Running
                ? $"UPnP IGD EN MARCHA en {status.GatewayAddress} " +
                  $"(HTTP {status.HttpPort}, IP externa {status.ExternalAddress})."
                : "UPnP IGD detenido (foto de la última sesión).");
        }
        Console.WriteLine(
            $"  SSDP: {status.SsdpSearches} búsqueda(s), SOAP: " +
            $"{status.SoapActions} acción(es), rechazadas: {status.Rejected}.");
        if (status.Mappings.Count == 0)
        {
            Console.WriteLine(
                "  Sin mapeos UPnP. Cuando la Xbox (u otro cliente) pida " +
                "puertos aparecerán aquí; mira también el log del servicio.");
        }
        else
        {
            Console.WriteLine($"  Mapeos UPnP ({status.Mappings.Count}):");
            foreach (UpnpMappingSnapshot m in status.Mappings)
            {
                Console.WriteLine(
                    $"    {m.Protocol} {m.ExternalPort} -> " +
                    $"{m.InternalAddress}:{m.InternalPort}" +
                    (string.IsNullOrEmpty(m.Description)
                        ? "" : $" «{m.Description}»") +
                    $" hasta {m.ExpiresAt.ToLocalTime():yyyy-MM-dd HH:mm}");
            }
        }
        if (status.LastError is not null)
            Console.WriteLine($"  Último error: {status.LastError}");
    }

    private static void PrintNatStatus(OwnNetworkNatStatus s)
    {
        Console.WriteLine(s.Running
            ? $"NAT propio EN MARCHA (backend {s.Backend}) desde " +
              $"{s.StartedAt?.ToLocalTime():HH:mm:ss}."
            : $"NAT propio detenido (backend {s.Backend}; foto de la última sesión).");
        if (s.ExternalAddress is not null)
            Console.WriteLine(
                $"  Clientes -> {s.ExternalAddress} por «{s.UpstreamConnectionName}» " +
                $"(AP «{s.DownstreamConnectionName}»)");
        Console.WriteLine($"  Mapeos activos:        {s.ActiveMappings} (creados {s.MappingsCreated})");
        Console.WriteLine($"  Traducidos:            salida {s.PacketsOutTranslated}, entrada {s.PacketsInTranslated}, hairpin {s.HairpinPackets}");
        Console.WriteLine($"  Inyectados:            upstream {s.InjectedUpstream}, downstream {s.InjectedDownstream}, fallos {s.InjectFailures}");
        Console.WriteLine($"  Consumidos por driver: cliente {s.ConsumedClient}, upstream {s.ConsumedUpstream}");
        Console.WriteLine($"  Descartes:             NAT {s.NatDrops}, captura perdida {s.CaptureDropped}, vecino desconocido {s.DroppedNeighborUnknown}, malformados {s.DroppedMalformed}");
        if (s.LastError is not null)
            Console.WriteLine($"  Último error:          {s.LastError}");
        if (s.CaptureDropped > 0)
            Console.WriteLine(
                "  Aviso: la cola de captura se llenó alguna vez; esos paquetes " +
                "consumidos se perdieron (TCP reintenta). Si crece mucho, el " +
                "bucle no drena bastante rápido para esta carga.");
    }

    /// <summary>
    /// ohctl rollback-ics: vuelta a ICS en un comando. Para el hotspot
    /// en marcha (sea red propia o lo que sea), fija el modo ICS en
    /// los ajustes y arranca de nuevo en ICS. Con servicio es
    /// inmediato; en directo pide la parada al proceso dueno y arranca
    /// en primer plano (como «ohctl start»).
    /// </summary>
    private static async Task<int> RollbackIcsAsync(string[] args)
    {
        if (!TryExtractModeFlags(args, out ModePreference preference, out string[] rest))
            return UsageError("No puedes usar --direct y --service a la vez.");
        if (rest.Length > 0)
            return rest[0] is "--help" or "-h"
                ? Help()
                : UsageError($"Opción no reconocida: {rest[0]}");

        ResolvedMode mode = await ResolveModeAsync(preference);
        if (mode.UseService)
        {
            HotspotStatusSnapshot before = await mode.Client!.GetStatusAsync();
            if (before.State != HotspotState.Detenido)
            {
                Console.WriteLine(
                    $"Deteniendo el hotspot «{before.Ssid}» ({before.NetworkMode})…");
                await mode.Client.StopAsync();
            }
            Console.WriteLine("Arrancando en modo ICS (estable)…");
            HotspotStatusSnapshot snapshot = await mode.Client.StartAsync(
                new IpcStartParams { NetworkMode = NetworkMode.Ics });
            PrintSnapshot(snapshot);
            Console.WriteLine(
                "Rollback completado: hotspot en ICS y modo fijado a ICS " +
                "para los próximos arranques.");
            return 0;
        }

        // Directo: parar el dueno si lo hay y arrancar en ICS aqui.
        if (LiveRuntimeState() is { } runtime)
        {
            Console.WriteLine(
                $"Pidiendo la parada del hotspot «{runtime.Ssid}» " +
                $"(proceso {runtime.ProcessId})…");
            RuntimeStateStore.RequestStop();
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (DateTimeOffset.UtcNow < deadline
                   && RuntimeStateStore.TryRead() is not null)
                await Task.Delay(500);
            if (RuntimeStateStore.TryRead() is not null)
            {
                Console.Error.WriteLine(
                    "El hotspot no se detuvo en 20 segundos; no se arranca " +
                    "ICS encima. Deténlo desde su aplicación/consola y " +
                    "repite «ohctl rollback-ics».");
                return 1;
            }
        }
        Console.WriteLine("Arrancando en modo ICS (estable, primer plano)…");
        return await StartDirectAsync(
            preference, ssid: null, password: null, upstream: null,
            force: false, networkMode: NetworkMode.Ics);
    }

    /// <summary>ohctl dns [stats|reload]: estadísticas del DNS propio.</summary>
    private static async Task<int> DnsAsync(string[] args)
    {
        if (!TryExtractModeFlags(args, out ModePreference preference, out string[] rest))
            return UsageError("No puedes usar --direct y --service a la vez.");
        string action = rest.Length == 0 ? "stats" : rest[0].ToLowerInvariant();
        if (rest.Length > 1 || action is not ("stats" or "reload"))
        {
            return rest.Length == 1 && rest[0] is "--help" or "-h"
                ? Help()
                : UsageError("dns acepta «stats» o «reload».");
        }

        ResolvedMode mode = await ResolveModeAsync(preference);
        if (!mode.UseService)
        {
            Console.WriteLine(
                "En modo directo las estadísticas DNS viven en el proceso dueño " +
                "del hotspot y ohctl no puede leerlas desde fuera. Con el " +
                "servicio en marcha, «ohctl dns stats» las muestra en vivo. " +
                "El resumen de configuración sí está disponible:");
            PrintNetworkModeSummary(SettingsStore.Load());
            return action == "stats" ? 0 : 1;
        }

        OwnNetworkDnsStatus status = action == "reload"
            ? await mode.Client!.ReloadDnsBlocklistAsync()
            : await mode.Client!.GetDnsStatsAsync();
        if (action == "reload")
        {
            Console.WriteLine(status.Running
                ? $"Lista de bloqueo recargada: {status.BlockedDomainCount} dominio(s)."
                : "El DNS propio no está en marcha; la lista se cargará al " +
                  "arrancar en modo red propia.");
        }
        PrintDnsStatus(status);
        return 0;
    }

    private static void PrintDnsStatus(OwnNetworkDnsStatus status)
    {
        Console.WriteLine(
            $"DNS propio: {(status.Running ? "en marcha" : "detenido")}" +
            (status.Upstreams.Count > 0
                ? $", upstream {string.Join(", ", status.Upstreams)}"
                : "") +
            $", bloqueo {(status.BlockingEnabled ? "activado" : "desactivado")} " +
            $"({status.BlockResponse}, {status.BlockedDomainCount} dominio(s) en la lista)" +
            (status.BlocklistPath is not null
                ? $", archivo «{status.BlocklistPath}»"
                : "") + ".");
        if (status.Statistics is not { } stats)
        {
            Console.WriteLine(
                "Sin estadísticas todavía: arranca el hotspot en modo red " +
                "propia («ohctl mode own» y «ohctl start»).");
            return;
        }
        Console.WriteLine($"  Consultas:          {stats.Queries} " +
                          $"({stats.TcpQueries} por TCP)");
        Console.WriteLine($"  Bloqueadas:         {stats.Blocked}");
        Console.WriteLine($"  De caché:           {stats.CacheHits} " +
                          $"({stats.NegativeCacheHits} negativas)");
        Console.WriteLine($"  Reenviadas:         {stats.Forwarded} " +
                          $"({stats.UpstreamAttempts} intentos upstream, " +
                          $"{stats.Errors} errores)");
        Console.WriteLine($"  Hosts estáticos:    {stats.StaticHostAnswers}");
        Console.WriteLine($"  SERVFAIL:           {stats.ServFail}");
        Console.WriteLine($"  Malformadas:        {stats.Malformed}");
        Console.WriteLine($"  Descartadas (flood):{stats.Dropped}");
    }

    /// <summary>ohctl leases: concesiones DHCP vigentes y reservas.</summary>
    private static async Task<int> LeasesAsync(string[] args)
    {
        if (!TryExtractModeFlags(args, out ModePreference preference, out string[] rest))
            return UsageError("No puedes usar --direct y --service a la vez.");
        if (rest.Length > 0)
            return rest[0] is "--help" or "-h"
                ? Help()
                : UsageError($"Opción no reconocida: {rest[0]}");

        ResolvedMode mode = await ResolveModeAsync(preference);
        IReadOnlyList<DhcpLeaseSnapshot> leases;
        IReadOnlyList<DhcpReservationSetting> reservations;
        if (mode.UseService)
        {
            IpcLeasesResult result = await mode.Client!.GetLeasesAsync();
            leases = result.Leases;
            reservations = result.Reservations;
            Console.WriteLine(
                $"Hotspot {(result.HotspotActive ? "activo" : "detenido")}, " +
                $"modo {NetworkModeText(result.NetworkMode)}.");
        }
        else
        {
            leases = DhcpLeaseFile.ReadActiveLeases(new HotspotLogger());
            reservations = SettingsStore.Load().DhcpReservations;
            Console.WriteLine(
                "Concesiones leídas de dhcp-leases.json (foto persistida; " +
                "con el servicio serían en vivo).");
        }

        if (leases.Count == 0)
        {
            Console.WriteLine(
                "Sin concesiones DHCP vigentes. En modo ICS las IPs las " +
                "reparte Windows y no se pueden listar; en red propia " +
                "aparecerán aquí al conectarse los clientes.");
        }
        else
        {
            Console.WriteLine($"Concesiones vigentes ({leases.Count}):");
            foreach (DhcpLeaseSnapshot lease in leases)
            {
                Console.WriteLine(
                    $"  - {lease.IpAddress}  {lease.MacAddress}" +
                    (lease.Hostname is not null ? $"  «{lease.Hostname}»" : "") +
                    (lease.IsReservation ? "  (reserva)" : "") +
                    $"  hasta {lease.ExpiresAt.ToLocalTime():yyyy-MM-dd HH:mm}");
            }
        }

        if (reservations.Count == 0)
        {
            Console.WriteLine(
                "Sin reservas. Crea una con «ohctl reserve MAC [IP]».");
        }
        else
        {
            Console.WriteLine($"Reservas configuradas ({reservations.Count}):");
            foreach (DhcpReservationSetting reservation in reservations)
            {
                Console.WriteLine(
                    $"  - {reservation.MacAddress} -> {reservation.IpAddress}" +
                    (reservation.Name is not null ? $"  «{reservation.Name}»" : ""));
            }
        }
        return 0;
    }

    /// <summary>
    /// ohctl reserve MAC [IP] [--name NOMBRE...]: sin IP reserva la que
    /// el cliente tiene ahora. Se aplica en el próximo arranque en red
    /// propia.
    /// </summary>
    private static async Task<int> ReserveAsync(string[] args)
    {
        var preference = ModePreference.Auto;
        var positional = new List<string>();
        string? name = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--direct" or "--service":
                    ModePreference requested = args[i] == "--direct"
                        ? ModePreference.Directo
                        : ModePreference.Servicio;
                    if (preference != ModePreference.Auto && preference != requested)
                        return UsageError("No puedes usar --direct y --service a la vez.");
                    preference = requested;
                    break;
                case "--name":
                    if (i + 1 >= args.Length)
                        return UsageError("--name necesita un valor.");
                    name = string.Join(" ", args[(i + 1)..]);
                    i = args.Length;
                    break;
                case "--help" or "-h":
                    PrintUsage();
                    return 0;
                default:
                    positional.Add(args[i]);
                    break;
            }
        }
        if (positional.Count is 0 or > 2)
        {
            return UsageError(
                "reserve necesita MAC y opcionalmente IP: " +
                "ohctl reserve AA:BB:CC:DD:EE:FF [192.168.138.50] [--name Nombre]");
        }
        string mac = positional[0];
        string? ip = positional.Count == 2 ? positional[1] : null;
        if (MacAddressInfo.Normalize(mac) is null)
        {
            Console.Error.WriteLine(
                $"Error: «{mac}» no es una dirección MAC válida (AA:BB:CC:DD:EE:FF).");
            return 1;
        }

        ResolvedMode mode = await ResolveModeAsync(preference);
        IpcReservationsResult result;
        if (mode.UseService)
        {
            result = await mode.Client!.ReserveClientAsync(mac, ip, name);
        }
        else
        {
            HotspotSettings settings = SettingsStore.Load();
            string effectiveIp = ip ?? FindKnownClientIp(mac)
                ?? throw new HotspotException(
                    "InvalidReservation",
                    $"No se conoce la IP actual de {mac}; indica la IP a " +
                    "reservar: ohctl reserve " + mac + " 192.168.138.50");
            DhcpReservationSetting reservation =
                DhcpReservations.AddOrUpdate(settings, mac, effectiveIp, name);
            SettingsStore.Save(settings);
            result = new IpcReservationsResult(
                settings.Clone().DhcpReservations,
                AppliesOnNextStart: LiveRuntimeState() is not null,
                Message: $"Reserva guardada: {reservation.MacAddress} tendrá " +
                         $"la IP {reservation.IpAddress} en el próximo arranque " +
                         "en modo red propia.");
        }
        Console.WriteLine(result.Message);
        PrintReservations(result.Reservations);
        return 0;
    }

    private static async Task<int> UnreserveAsync(string[] args)
    {
        if (!TryExtractModeFlags(args, out ModePreference preference, out string[] rest))
            return UsageError("No puedes usar --direct y --service a la vez.");
        if (rest.Length != 1)
        {
            return rest.Length == 1 && rest[0] is "--help" or "-h"
                ? Help()
                : UsageError("unreserve necesita la MAC: ohctl unreserve AA:BB:CC:DD:EE:FF");
        }
        string mac = rest[0];
        if (MacAddressInfo.Normalize(mac) is null)
        {
            Console.Error.WriteLine(
                $"Error: «{mac}» no es una dirección MAC válida (AA:BB:CC:DD:EE:FF).");
            return 1;
        }

        ResolvedMode mode = await ResolveModeAsync(preference);
        IpcReservationsResult result;
        if (mode.UseService)
        {
            result = await mode.Client!.UnreserveClientAsync(mac);
        }
        else
        {
            HotspotSettings settings = SettingsStore.Load();
            bool removed = DhcpReservations.Remove(settings, mac);
            if (removed)
                SettingsStore.Save(settings);
            result = new IpcReservationsResult(
                settings.Clone().DhcpReservations,
                AppliesOnNextStart: LiveRuntimeState() is not null,
                Message: removed
                    ? "Reserva retirada; se aplicará en el próximo arranque " +
                      "en modo red propia."
                    : "Ese dispositivo no tenía reserva; no se ha cambiado nada.");
        }
        Console.WriteLine(result.Message);
        PrintReservations(result.Reservations);
        return 0;
    }

    private static string? FindKnownClientIp(string mac)
    {
        string normalized = MacAddressInfo.Normalize(mac) ?? mac;
        string? fromLeases = DhcpLeaseFile.ReadActiveLeases(new HotspotLogger())
            .FirstOrDefault(l => string.Equals(
                l.MacAddress, normalized, StringComparison.OrdinalIgnoreCase))
            ?.IpAddress;
        if (fromLeases is not null)
            return fromLeases;
        using var engine = new HotspotEngine(new HotspotLogger());
        return engine.GetClientHistory()
            .FirstOrDefault(c => string.Equals(
                c.MacAddress, normalized, StringComparison.OrdinalIgnoreCase))
            ?.IpAddress;
    }

    private static void PrintReservations(
        IReadOnlyList<DhcpReservationSetting> reservations)
    {
        if (reservations.Count == 0)
        {
            Console.WriteLine("Reservas: ninguna.");
            return;
        }
        Console.WriteLine($"Reservas ({reservations.Count}):");
        foreach (DhcpReservationSetting reservation in reservations)
        {
            Console.WriteLine(
                $"  - {reservation.MacAddress} -> {reservation.IpAddress}" +
                (reservation.Name is not null ? $"  «{reservation.Name}»" : ""));
        }
    }

    // ------------------------------------------------------------------
    // qr
    // ------------------------------------------------------------------

    private static async Task<int> QrAsync(string[] args)
    {
        if (!TryExtractModeFlags(args, out ModePreference preference, out string[] rest))
            return UsageError("No puedes usar --direct y --service a la vez.");
        if (rest.Length > 0)
            return rest[0] is "--help" or "-h"
                ? Help()
                : UsageError($"Opción no reconocida: {rest[0]}");

        ResolvedMode mode = await ResolveModeAsync(preference);
        HotspotSettings settings = mode.UseService
            ? await mode.Client!.GetSettingsAsync()
            : SettingsStore.Load();

        // WifiQrCode.Create valida SSID/clave y capacidad; sus errores ya
        // son accionables en español (HotspotException -> código 1).
        QrCodeMatrix matrix = WifiQrCode.Create(settings.Ssid, settings.Password);

        Console.WriteLine($"Red «{settings.Ssid}» — apunta la cámara del móvil para unirte:");
        Console.WriteLine();
        PrintQr(matrix);
        Console.WriteLine();
        Console.WriteLine(
            "La clave va dentro del código QR (no se imprime en texto). " +
            "Si la cámara no lo lee, aleja un poco el móvil o sube el brillo " +
            "de la pantalla.");
        return 0;
    }

    /// <summary>
    /// Pinta la matriz con zona tranquila de 4 módulos. En consola
    /// interactiva usa fondos ANSI blanco/negro (polaridad correcta sea
    /// cual sea el tema de la terminal); con la salida redirigida usa
    /// bloques Unicode de media altura, sin códigos de escape.
    /// </summary>
    private static void PrintQr(QrCodeMatrix matrix)
    {
        const int quiet = 4;
        int total = matrix.Size + quiet * 2;
        bool Dark(int x, int y) =>
            x >= quiet && y >= quiet
            && x < quiet + matrix.Size && y < quiet + matrix.Size
            && matrix.IsDark(x - quiet, y - quiet);

        if (!Console.IsOutputRedirected)
        {
            for (int y = 0; y < total; y++)
            {
                var line = new StringBuilder();
                for (int x = 0; x < total; x++)
                    line.Append(Dark(x, y) ? "\u001b[48;5;0m  " : "\u001b[48;5;15m  ");
                line.Append("\u001b[0m");
                Console.WriteLine(line.ToString());
            }
            return;
        }

        for (int y = 0; y < total; y += 2)
        {
            var line = new StringBuilder();
            for (int x = 0; x < total; x++)
            {
                bool top = Dark(x, y);
                bool bottom = y + 1 < total && Dark(x, y + 1);
                line.Append((top, bottom) switch
                {
                    (true, true) => '█',
                    (true, false) => '▀',
                    (false, true) => '▄',
                    _ => ' ',
                });
            }
            Console.WriteLine(line.ToString());
        }
    }

    // ------------------------------------------------------------------
    // Presentación compartida
    // ------------------------------------------------------------------

    private static void PrintSnapshot(HotspotStatusSnapshot snapshot)
    {
        Console.WriteLine($"Estado: {StateText(snapshot.State)}.");
        Console.WriteLine($"  Red (SSID):            {snapshot.Ssid ?? "—"}");
        Console.WriteLine($"  Modo de red:           {NetworkModeText(snapshot.NetworkMode)}" +
                          (snapshot.GatewayAddress is not null
                              ? $" (gateway {snapshot.GatewayAddress}, DHCP " +
                                $"{(snapshot.DhcpServerRunning ? "propio en marcha" : "propio detenido")}, " +
                                $"DNS {(snapshot.DnsServerRunning ? "propio en marcha" : "propio detenido")})"
                              : ""));
        if (snapshot.OwnNetworkBackend is not null)
            Console.WriteLine(
                $"  Backend NAT:           {snapshot.OwnNetworkBackend}" +
                (snapshot.OwnNetworkBackend == "DriverNat"
                    ? $" (mapeos activos {snapshot.NatActiveMappings}; detalle con «ohctl nat»)"
                    : ""));
        Console.WriteLine($"  Conexión a compartir:  {snapshot.UpstreamConnectionName ?? "—"}");
        if (snapshot.DownstreamConnectionName is not null)
            Console.WriteLine($"  Adaptador del hotspot: {snapshot.DownstreamConnectionName}");
        if (snapshot.StartedAt is { } startedAt)
            Console.WriteLine($"  Desde:                 {startedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        if (snapshot.State == HotspotState.Activo)
            Console.WriteLine($"  Clientes en la sesión: {snapshot.ClientCount}");
        Console.WriteLine(snapshot.IsService
            ? $"  Proceso:               servicio Open Hotspot (PID {snapshot.ProcessId})"
            : $"  Proceso:               {snapshot.ProcessId}");
    }

    private static void PrintConnections(IReadOnlyList<ConnectionInfo> connections)
    {
        if (connections.Count == 0)
        {
            Console.WriteLine("  (ninguna)");
            return;
        }

        foreach (ConnectionInfo c in connections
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

    /// <summary>Imprime las comprobaciones; devuelve cuántas son Error.</summary>
    private static int PrintChecks(IReadOnlyList<DiagnosticCheck> checks)
    {
        if (checks.Count == 0)
        {
            Console.WriteLine("  (sin comprobaciones)");
            return 0;
        }

        foreach (DiagnosticCheck check in checks)
        {
            Console.WriteLine($"  [{check.Severity}] {check.Title}");
            Console.WriteLine($"      {check.Message}");
        }
        return checks.Count(c => c.Severity == DiagnosticSeverity.Error);
    }

    private static string DescribeClientShort(HotspotClient client)
    {
        string name = string.IsNullOrWhiteSpace(client.Name)
            ? "Sin nombre"
            : client.Name;
        string vendor = client.IsRandomizedMac
            ? "MAC aleatoria"
            : client.Vendor ?? "fabricante desconocido";
        string ip = string.IsNullOrWhiteSpace(client.IpAddress)
            ? "sin IP conocida"
            : client.IpAddress;
        return $"{name} — {vendor} · {ip} · {client.MacAddress}";
    }

    private static string DescribeClientStatus(HotspotClient client, DateTimeOffset now)
    {
        string times = client.TimesSeen switch
        {
            <= 0 => "",
            1 => " · visto 1 vez",
            _ => $" · visto {client.TimesSeen} veces",
        };
        if (client.IsConnected)
        {
            string since = client.ConnectedSince is { } connectedSince
                ? $"Conectado desde las {connectedSince.ToLocalTime():HH:mm:ss}"
                : "Conectado";
            string session = client.SessionSeconds >= 60
                ? $" · sesión de {FormatDuration(TimeSpan.FromSeconds(client.SessionSeconds))}"
                : "";
            return since + session + times;
        }

        DateTimeOffset lastSeen = client.HistoryLastSeen ?? client.LastSeen;
        return $"Última vez: {FormatWhen(lastSeen, now)} ({FormatRelative(lastSeen, now)})"
               + times;
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalDays >= 1)
            return $"{(int)duration.TotalDays} día(s) {duration.Hours} h";
        if (duration.TotalHours >= 1)
            return $"{(int)duration.TotalHours} h {duration.Minutes:00} min";
        return $"{Math.Max(1, (int)duration.TotalMinutes)} min";
    }

    private static string FormatWhen(DateTimeOffset when, DateTimeOffset now)
    {
        DateTime local = when.ToLocalTime().DateTime;
        if (local.Date == now.ToLocalTime().Date)
            return $"hoy a las {local:HH:mm}";
        if (local.Date == now.ToLocalTime().Date.AddDays(-1))
            return $"ayer a las {local:HH:mm}";
        return local.ToString("dd/MM/yyyy HH:mm");
    }

    private static string FormatRelative(DateTimeOffset when, DateTimeOffset now)
    {
        TimeSpan ago = now - when;
        if (ago < TimeSpan.FromMinutes(1))
            return "hace unos segundos";
        if (ago < TimeSpan.FromHours(1))
            return $"hace {(int)ago.TotalMinutes} min";
        if (ago < TimeSpan.FromDays(1))
            return $"hace {(int)ago.TotalHours} h {ago.Minutes:00} min";
        return $"hace {(int)ago.TotalDays} día(s)";
    }

    // ------------------------------------------------------------------
    // Ayuda y utilidades
    // ------------------------------------------------------------------

    private static int Help()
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

    private static void PrintUsage()
    {
        Console.WriteLine("""
            ohctl — control por consola de Open Hotspot

            Uso:
              ohctl start [--ssid NOMBRE] [--pass CLAVE] [--upstream "Conexión"] [--mode ics|own] [--force]
              ohctl stop
              ohctl status
              ohctl clients [--history]
              ohctl diagnostics [--upstream "Conexión"]
              ohctl rename [--direct|--service] MAC [NOMBRE... | --clear]
              ohctl mode [ics|own]
              ohctl dns [stats|reload]
              ohctl nat
              ohctl upnp [on|off]
              ohctl rollback-ics
              ohctl leases
              ohctl reserve MAC [IP] [--name Nombre]
              ohctl unreserve MAC
              ohctl qr
              ohctl help

            Modo de operación (todos los comandos lo indican al ejecutarse):
              Si el servicio Windows Open Hotspot responde, ohctl lo controla
              por IPC sin necesitar administrador y «start» no se queda en
              primer plano: el hotspot vive en el servicio. Si el servicio
              no está instalado o está detenido, se usa el modo directo de
              la fase 1 (motor en este proceso; «start» en primer plano y
              puede requerir consola de administrador).
              --service  Fuerza el servicio: si no responde, error.
              --direct   Fuerza el modo directo aunque el servicio responda.

            Comandos:
              start       Inicia el hotspot. Sin opciones usa los ajustes
                          guardados; las opciones tienen prioridad y se
                          guardan. --force continúa aunque haya conflicto
                          de subred. En modo directo se queda en primer
                          plano hasta Enter, Ctrl+C u «ohctl stop» desde
                          otra consola.
              stop        Detiene el hotspot en marcha. Si no hay ninguno,
                          lo indica y sale con código 1.
              status      Estado del hotspot, conexiones disponibles y
                          diagnóstico con severidades.
              clients     Clientes de la sesión (conectados e historial
                          reciente). Con --history, todo el historial
                          conocido, también con el hotspot detenido. Sin
                          hotspot activo y sin --history, código 1.
              diagnostics Comprobaciones de diagnóstico (adaptador Wi-Fi,
                          servicio, ICS, upstream, conflicto de subred,
                          filtros ajenos) con severidad y mensaje
                          accionable. Sale con código 1 si hay errores
                          bloqueantes.
              rename      Pone nombre personalizado a un cliente por su MAC
                          (persistente; funciona aunque no esté conectado).
                          El nombre puede ir sin comillas. --clear lo quita.
              mode        Muestra el modo de red configurado (ICS estable o
                          red propia experimental) y su resumen; con ics|own
                          lo cambia (hotspot detenido).
              dns         Estadísticas del DNS propio (consultas, bloqueos,
                          caché). «dns reload» recarga la lista de bloqueo
                          en caliente. En vivo solo con el servicio.
              nat         Estadísticas del NAT propio vía driver (red
                          propia): mapeos, traducidos, consumidos.
              upnp        Estado del UPnP IGD (red propia con NAT propio)
                          y mapeos de puertos pedidos por los clientes
                          (p. ej. la Xbox). Con on|off, interruptor
                          persistente aplicado en caliente si la red
                          propia esta activa. En vivo solo con el
                          servicio.
              rollback-ics Vuelta al modo ICS en un comando.
              leases      Concesiones DHCP vigentes (red propia) y reservas
                          configuradas.
              reserve     Reserva una IP fija para una MAC (sin IP, la que
                          tiene ahora). Se aplica en el próximo arranque en
                          modo red propia.
              unreserve   Quita la reserva de una MAC.
              qr          Muestra en la terminal el código QR para unirse a
                          la red guardada (la clave va dentro del QR, no se
                          imprime en texto).
              help        Muestra esta ayuda.

            Códigos de salida: 0 correcto, 1 error de ejecución, 2 uso incorrecto.
            """);
    }
}
