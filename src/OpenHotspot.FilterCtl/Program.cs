// ohfilterctl — herramienta de prueba en modo usuario del driver
// ohfilter.sys (fase 3 v0, pass-through: solo cuenta paquetes/bytes
// por adaptador, no toca el tráfico y aún no hace NAT).
//
// Comandos:
//   ohfilterctl version              versión del driver y del protocolo
//   ohfilterctl counters             contadores por adaptador (una foto)
//   ohfilterctl counters --watch N   refresca cada N segundos con tasas
//                                    (N opcional, por defecto 2; Ctrl+C para salir)
//   ohfilterctl reset                pone a cero todos los contadores
//                                    (v0 no tiene reset por adaptador)
//   ohfilterctl capture              captura paquetes 10 s (máx. 200)
//   ohfilterctl capture --seconds N --max M
//                                    captura N segundos / M paquetes;
//                                    resumen por paquete, Ctrl+C para
//
// El dispositivo \\.\OpenHotspotFilter exige administrador (ACL del
// driver): ejecuta esto desde PowerShell como administrador.
//
// Códigos de salida (como ohctl):
//   0  correcto
//   1  error de ejecución (driver no instalado, falta administrador,
//      versión incompatible, error Win32)
//   2  uso incorrecto (comando u opción no reconocidos, falta un valor;
//      también ejecutar ohfilterctl sin argumentos)

using System.Globalization;
using System.Text;

namespace OpenHotspot.FilterCtl;

internal static class Program
{
    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-ES");

    private static int Main(string[] args)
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
                "version" => Version(rest),
                "counters" => Counters(rest),
                "reset" => Reset(rest),
                "capture" => Capture(rest),
                "help" or "--help" or "-h" or "/?" => Help(),
                _ => UnknownCommand(args[0]),
            };
        }
        catch (FilterException ex)
        {
            PrintActionableError(ex);
            return 1;
        }
    }

    // --- Comandos -----------------------------------------------------------

    private static int Version(string[] args)
    {
        if (args.Length > 0)
            return UnknownOption(args[0], "version");

        using FilterDevice device = FilterDevice.Open();
        FilterVersion version = device.GetVersion();

        Console.WriteLine($"Driver ohfilter ({Contract.DevicePath})");
        Console.WriteLine(
            $"  Versión del driver : {version.DriverMajor}." +
            $"{version.DriverMinor}");
        Console.WriteLine(
            $"  Protocolo IOCTL    : {version.ProtocolVersion} " +
            $"(esta herramienta habla el {Contract.ProtocolVersion})");
        Console.WriteLine(
            "  Modo               : pass-through (cuenta paquetes/" +
            "bytes; no modifica el tráfico, sin NAT todavía)");
        Console.WriteLine(
            "  Captura            : " +
            (version.CaptureSupported
                ? "soportada (apagada por defecto; ohfilterctl capture)"
                : "no soportada por este driver (hace falta 0.2+)"));
        Console.WriteLine(
            $"  Adaptadores máx.   : {version.MaxAdapters} por respuesta");

        if (!version.ProtocolCompatible)
        {
            Console.WriteLine();
            Console.WriteLine(
                "ERROR: versión de protocolo incompatible. Actualiza " +
                "ohfilterctl y el driver a la misma versión (compila la " +
                "solución y reinstala el driver con " +
                "scripts\\driver\\instalar-driver.ps1).");
            return 1;
        }
        return 0;
    }

    private static int Counters(string[] args)
    {
        int? watchSeconds = null;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i].ToLowerInvariant();
            if (arg is "--watch" or "-w")
            {
                watchSeconds = 2;
                if (i + 1 < args.Length &&
                    int.TryParse(args[i + 1], out int seconds))
                {
                    watchSeconds = seconds;
                    i++;
                }
                if (watchSeconds < 1 || watchSeconds > 3600)
                {
                    Console.WriteLine(
                        "ERROR: --watch espera un número de segundos " +
                        "entre 1 y 3600 (ejemplo: counters --watch 2).");
                    return 2;
                }
            }
            else
            {
                return UnknownOption(args[i], "counters");
            }
        }

        using FilterDevice device = FilterDevice.Open();
        device.EnsureCompatible();

        if (watchSeconds is null)
        {
            PrintCounters(device.GetCounters(), previous: null,
                elapsedSeconds: 0);
            return 0;
        }

        return Watch(device, watchSeconds.Value);
    }

    private static int Watch(FilterDevice device, int intervalSeconds)
    {
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true; // salir limpio, sin matar el proceso a lo bruto
            cancel.Cancel();
        };

        bool interactive = !Console.IsOutputRedirected;
        CountersSnapshot? previous = null;
        DateTimeOffset previousAt = default;

        Console.WriteLine(
            $"Contadores cada {intervalSeconds} s. Ctrl+C para salir.");
        while (!cancel.IsCancellationRequested)
        {
            DateTimeOffset now = DateTimeOffset.Now;
            CountersSnapshot counters = device.GetCounters();
            double elapsed = previous is null
                ? 0
                : (now - previousAt).TotalSeconds;

            if (interactive)
            {
                try { Console.Clear(); }
                catch (IOException) { /* sin consola real: seguir imprimiendo */ }
            }
            Console.WriteLine(
                $"=== {now.ToString("HH:mm:ss", Es)} — contadores ohfilter " +
                $"(cada {intervalSeconds} s, Ctrl+C para salir) ===");
            PrintCounters(counters, previous, elapsed);

            previous = counters;
            previousAt = now;

            try
            {
                Task.Delay(TimeSpan.FromSeconds(intervalSeconds),
                    cancel.Token).Wait(cancel.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        Console.WriteLine();
        Console.WriteLine("Fin de la vigilancia de contadores.");
        return 0;
    }

    private static int Reset(string[] args)
    {
        if (args.Length > 0)
        {
            Console.WriteLine(
                $"ERROR: «reset» no acepta argumentos («{args[0]}»): el " +
                "driver v0 pone a cero los contadores de todos los " +
                "adaptadores a la vez.");
            return 2;
        }

        using FilterDevice device = FilterDevice.Open();
        device.EnsureCompatible();
        device.ResetCounters();

        Console.WriteLine(
            "Contadores de todos los adaptadores puestos a cero.");
        Console.WriteLine();
        PrintCounters(device.GetCounters(), previous: null,
            elapsedSeconds: 0);
        return 0;
    }

    // --- Captura ------------------------------------------------------------
    //
    // Enciende la captura, drena la cola cada 100 ms imprimiendo un
    // resumen por paquete y apaga al salir (tiempo, máximo o Ctrl+C).
    // Si el proceso muere sin apagar, el driver apaga solo al
    // cerrarse el último handle (fail-open). El tráfico nunca se
    // modifica: la captura copia y el original sigue su camino.

    private static int Capture(string[] args)
    {
        int seconds = 10;
        int maxPackets = 200;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i].ToLowerInvariant();
            if (arg is "--seconds" or "-s" or "--max" or "-n")
            {
                if (i + 1 >= args.Length ||
                    !int.TryParse(args[i + 1], out int value))
                {
                    Console.WriteLine(
                        $"ERROR: {arg} espera un número " +
                        "(ejemplo: capture --seconds 15 --max 100).");
                    return 2;
                }
                if (arg is "--seconds" or "-s")
                    seconds = value;
                else
                    maxPackets = value;
                i++;
            }
            else
            {
                return UnknownOption(args[i], "capture");
            }
        }
        if (seconds < 1 || seconds > 3600 ||
            maxPackets < 1 || maxPackets > 100000)
        {
            Console.WriteLine(
                "ERROR: --seconds entre 1 y 3600 y --max entre 1 y " +
                "100000 (ejemplo: capture --seconds 15 --max 100).");
            return 2;
        }

        using FilterDevice device = FilterDevice.Open();
        FilterVersion version = device.EnsureCompatible();
        if (!version.CaptureSupported)
        {
            Console.WriteLine(
                $"ERROR: el driver instalado ({version.DriverMajor}." +
                $"{version.DriverMinor}) no soporta captura; hace " +
                "falta el 0.2 o superior. Instala el paquete nuevo " +
                "(driver\\packages\\listos\\package-full) y repite.");
            return 1;
        }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        CaptureStatus status = device.SetCapture(enabled: true);
        Console.WriteLine(
            $"Captura encendida {seconds} s (máx. {maxPackets} " +
            $"paquetes, cola de {status.Capacity}). Genera tráfico " +
            "(navega, ping, conecta el teléfono al hotspot). " +
            "Ctrl+C para parar.");
        Console.WriteLine(
            "El tráfico no se modifica: solo se copia a la cola.");

        int shown = 0;
        ulong firstTimestamp = 0;
        DateTimeOffset deadline =
            DateTimeOffset.Now.AddSeconds(seconds);
        try
        {
            while (!cancel.IsCancellationRequested &&
                   DateTimeOffset.Now < deadline &&
                   shown < maxPackets)
            {
                CaptureBatch batch = device.ReadCapture();
                status = batch.Status;
                foreach (CapturedPacket packet in batch.Packets)
                {
                    if (shown == 0)
                        firstTimestamp = packet.Timestamp100ns;
                    double ms = (packet.Timestamp100ns >= firstTimestamp
                        ? packet.Timestamp100ns - firstTimestamp
                        : 0) / 10000.0;
                    string truncated = packet.Truncated
                        ? $" truncado a {packet.Data.Length}"
                        : "";
                    Console.WriteLine(
                        $"#{packet.Sequence} +{ms.ToString("F1", Es)} ms " +
                        $"{(packet.IsTx ? "TX" : "RX")} if{packet.IfIndex} " +
                        $"{packet.OriginalLength} B{truncated}  " +
                        CaptureSummary.Describe(packet));
                    shown++;
                    if (shown >= maxPackets)
                        break;
                }
                if (batch.Packets.Count == 0)
                {
                    try
                    {
                        Task.Delay(100, cancel.Token).Wait(cancel.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            // Último drenaje antes de apagar: apagar descarta la cola.
            if (shown < maxPackets)
            {
                CaptureBatch batch = device.ReadCapture();
                status = batch.Status;
                foreach (CapturedPacket packet in batch.Packets)
                {
                    if (shown >= maxPackets)
                        break;
                    if (shown == 0)
                        firstTimestamp = packet.Timestamp100ns;
                    double ms = (packet.Timestamp100ns >= firstTimestamp
                        ? packet.Timestamp100ns - firstTimestamp
                        : 0) / 10000.0;
                    Console.WriteLine(
                        $"#{packet.Sequence} +{ms.ToString("F1", Es)} ms " +
                        $"{(packet.IsTx ? "TX" : "RX")} if{packet.IfIndex} " +
                        $"{packet.OriginalLength} B  " +
                        CaptureSummary.Describe(packet));
                    shown++;
                }
            }
        }
        finally
        {
            try
            {
                status = device.SetCapture(enabled: false);
            }
            catch (FilterException ex)
            {
                Console.WriteLine(
                    $"AVISO: no se pudo apagar la captura ({ex.Message}). " +
                    "Se apagará sola al cerrarse este proceso.");
            }
        }

        Console.WriteLine();
        Console.WriteLine(
            $"Captura apagada. Mostrados {shown}; totales del driver " +
            $"desde que cargó: capturados {Num(status.Captured)}, " +
            $"descartados por cola llena/copia imposible " +
            $"{Num(status.Dropped)}, truncados {Num(status.Truncated)}.");
        if (shown == 0)
        {
            Console.WriteLine(
                "No se vio ningún paquete: genera tráfico durante la " +
                "captura (abre una web, haz ping) y comprueba con " +
                "«counters» que los adaptadores cuentan. Si counters " +
                "avanza y capture no ve nada, guarda esta salida.");
        }
        return 0;
    }

    // --- Tabla de contadores --------------------------------------------------

    private static void PrintCounters(
        CountersSnapshot snapshot,
        CountersSnapshot? previous,
        double elapsedSeconds)
    {
        IReadOnlyList<AdapterCounters> counters = snapshot.Adapters;
        if (counters.Count == 0)
        {
            Console.WriteLine(
                "El driver está cargado pero aún no tiene ningún adaptador " +
                "enlazado.");
            Console.WriteLine(
                "Espera unos segundos y repite; si sigue así, comprueba " +
                "que haya adaptadores de red activos y revisa el estado " +
                "con scripts\\driver\\comprobar-requisitos.ps1.");
            return;
        }

        bool withRates = previous is not null && elapsedSeconds > 0;
        var previousByKey = previous?.Adapters.ToDictionary(c => c.Key);

        int nameWidth = Math.Max("Adaptador".Length,
            counters.Max(c => Math.Min(c.DisplayName.Length, 36)));

        string header =
            $"{"If",4}  {"Adaptador".PadRight(nameWidth)}  {"Estado",-12}" +
            $"{"Enlace",-11}{"MAC",-18}" +
            $"{"TX paq.",14}{"TX bytes",16}{"RX paq.",14}{"RX bytes",16}";
        if (withRates)
            header += $"{"TX/s",14}{"RX/s",14}";
        Console.WriteLine(header);
        Console.WriteLine(new string('-', header.Length));

        ulong totalTxPackets = 0, totalTxBytes = 0;
        ulong totalRxPackets = 0, totalRxBytes = 0;

        foreach (AdapterCounters c in counters)
        {
            totalTxPackets += c.TxPackets;
            totalTxBytes += c.TxBytes;
            totalRxPackets += c.RxPackets;
            totalRxBytes += c.RxBytes;

            string name = c.DisplayName.Length > 36
                ? c.DisplayName[..36]
                : c.DisplayName;
            string line =
                $"{c.IfIndex,4}  {name.PadRight(nameWidth)}  " +
                $"{c.Estado,-12}{c.Enlace,-11}" +
                $"{c.MacAddress ?? "—",-18}" +
                $"{Num(c.TxPackets),14}{Bytes(c.TxBytes),16}" +
                $"{Num(c.RxPackets),14}{Bytes(c.RxBytes),16}";

            if (withRates)
            {
                string txRate = "—", rxRate = "—";
                if (previousByKey is not null &&
                    previousByKey.TryGetValue(c.Key, out AdapterCounters? prev))
                {
                    // Si un contador bajó (reset o reenlace), no hay
                    // tasa válida en este intervalo.
                    if (c.TxBytes >= prev.TxBytes)
                        txRate = Rate((c.TxBytes - prev.TxBytes) / elapsedSeconds);
                    if (c.RxBytes >= prev.RxBytes)
                        rxRate = Rate((c.RxBytes - prev.RxBytes) / elapsedSeconds);
                }
                line += $"{txRate,14}{rxRate,14}";
            }
            Console.WriteLine(line);
        }

        Console.WriteLine(new string('-', header.Length));
        Console.WriteLine(
            $"{"",4}  {"TOTAL".PadRight(nameWidth)}  {"",-12}{"",-11}" +
            $"{"",-18}" +
            $"{Num(totalTxPackets),14}{Bytes(totalTxBytes),16}" +
            $"{Num(totalRxPackets),14}{Bytes(totalRxBytes),16}");
        if (snapshot.Truncated || snapshot.TotalAdapters > counters.Count)
        {
            Console.WriteLine(
                $"AVISO: hay {snapshot.TotalAdapters} módulos de filtro " +
                $"adjuntos y solo se muestran {counters.Count} " +
                $"(máximo {Contract.MaxAdapters} por respuesta).");
        }
        Console.WriteLine(
            "TX = enviado hacia la red, RX = recibido desde la red. " +
            "Paquetes = NET_BUFFERs que atravesaron el filtro; bytes " +
            "incluyen cabecera L2. Contadores acumulativos desde el " +
            "enlace del adaptador o desde el último «reset».");
    }

    private static string Num(ulong value) => value.ToString("N0", Es);

    private static string Bytes(ulong bytes)
    {
        string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0
            ? $"{bytes.ToString("N0", Es)} B"
            : $"{value.ToString("N1", Es)} {units[unit]}";
    }

    private static string Rate(double bytesPerSecond)
    {
        string[] units = { "B/s", "KiB/s", "MiB/s", "GiB/s" };
        double value = bytesPerSecond;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value.ToString("N1", Es)} {units[unit]}";
    }

    // --- Errores accionables y ayuda ------------------------------------------

    private static void PrintActionableError(FilterException ex)
    {
        Console.WriteLine($"ERROR: {ex.Message}");
        Console.WriteLine();
        switch (ex.Kind)
        {
            case FilterErrorKind.NotInstalled:
                Console.WriteLine(
                    "El driver ohfilter no está instalado o no está " +
                    "cargado. Para comprobarlo e instalarlo (PowerShell " +
                    "como administrador, desde la raíz del proyecto):");
                Console.WriteLine(
                    "  powershell -ExecutionPolicy Bypass -File " +
                    ".\\scripts\\driver\\comprobar-requisitos.ps1");
                Console.WriteLine(
                    "  powershell -ExecutionPolicy Bypass -File " +
                    ".\\scripts\\driver\\instalar-driver.ps1");
                Console.WriteLine(
                    "  sc.exe query OpenHotspotFilter   (debe existir y estar RUNNING)");
                Console.WriteLine(
                    "Si sc.exe start da ERROR 487, la firma paso y fallo la " +
                    "inicializacion: revisa LastInitStage/LastInitStatus en " +
                    "HKLM\\SYSTEM\\CurrentControlSet\\Services\\OpenHotspotFilter.");
                Console.WriteLine(
                    "Guía completa: docs\\FASE3-DRIVER-V0.md. Recuerda: " +
                    "hace falta test-signing activado y reiniciar antes " +
                    "de instalar; el modo ICS actual no se toca.");
                break;

            case FilterErrorKind.AccessDenied:
                Console.WriteLine(
                    "Falta administrador: el dispositivo del driver solo " +
                    "lo pueden abrir administradores y SYSTEM. Cierra " +
                    "esta consola, abre PowerShell con «Ejecutar como " +
                    "administrador» y repite el comando.");
                break;

            case FilterErrorKind.Incompatible:
                Console.WriteLine(
                    "El driver instalado y ohfilterctl no son de la misma " +
                    "versión. Compila la solución (build.ps1) y reinstala " +
                    "el driver de esa misma versión con " +
                    "scripts\\driver\\instalar-driver.ps1 (o desinstálalo " +
                    "con scripts\\driver\\desinstalar-driver.ps1). " +
                    "Contrato esperado: docs\\FASE3-DRIVER-V0.md.");
                break;

            default:
                Console.WriteLine(
                    "Comprueba el estado del driver con " +
                    "scripts\\driver\\comprobar-requisitos.ps1 y " +
                    "«sc.exe query OpenHotspotFilter». Si la red sigue viva pero " +
                    "esto falla siempre, guarda esta salida completa " +
                    "para diagnosticarla.");
                break;
        }
    }

    private static int Help()
    {
        PrintUsage();
        return 0;
    }

    private static int UnknownCommand(string command)
    {
        Console.WriteLine($"ERROR: comando no reconocido: «{command}».");
        Console.WriteLine();
        PrintUsage();
        return 2;
    }

    private static int UnknownOption(string option, string command)
    {
        Console.WriteLine(
            $"ERROR: opción no reconocida para «{command}»: «{option}».");
        Console.WriteLine();
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            "ohfilterctl — prueba del driver ohfilter.sys (fase 3 v0, " +
            "pass-through)");
        Console.WriteLine();
        Console.WriteLine("Uso (PowerShell como administrador):");
        Console.WriteLine(
            "  ohfilterctl version              versión del driver y " +
            "del protocolo");
        Console.WriteLine(
            "  ohfilterctl counters             contadores por adaptador");
        Console.WriteLine(
            "  ohfilterctl counters --watch N   refresca cada N segundos " +
            "con tasas TX/RX");
        Console.WriteLine(
            "                                   (N opcional, por " +
            "defecto 2; Ctrl+C para salir)");
        Console.WriteLine(
            "  ohfilterctl reset                pone a cero todos los " +
            "contadores");
        Console.WriteLine(
            "  ohfilterctl capture              captura paquetes " +
            "10 s (máx. 200, resumen por paquete)");
        Console.WriteLine(
            "  ohfilterctl capture --seconds N --max M");
        Console.WriteLine();
        Console.WriteLine(
            "El driver cuenta paquetes/bytes por adaptador y, solo si " +
            "se lo pides con capture,");
        Console.WriteLine(
            "copia paquetes a una cola para verlos: nunca modifica " +
            "el tráfico");
        Console.WriteLine(
            "y todavía no hace NAT. Guía: docs\\FASE3-DRIVER-V0.md.");
    }
}
