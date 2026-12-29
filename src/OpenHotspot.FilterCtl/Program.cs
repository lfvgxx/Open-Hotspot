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
//   ohfilterctl capture [--force]    captura paquetes 10 s (máx. 200);
//                                    se niega si el NAT propio corre
//                                    (drenaria su cola) salvo --force
//   ohfilterctl capture --seconds N --max M
//                                    captura N segundos / M paquetes;
//                                    resumen por paquete, Ctrl+C para
//   ohfilterctl inject-test          inyecta un ARP broadcast hacia
//                                    la red y una trama experimental
//                                    0x88B5 hacia la pila local, y se
//                                    verifica a sí mismo con capture
//   ohfilterctl inject-test --if N --arp-target A.B.C.D
//                                    adaptador e IP ARP concretos
//   ohfilterctl nat-dry-run [--seconds N] [--downstream-if N]
//                           [--upstream-if N]
//                                    escalon A de la integracion NAT:
//                                    captura, clasifica y traduce en
//                                    seco SIN inyectar ni consumir
//                                    (ICS sigue dando internet)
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
                "inject-test" => InjectTest(rest),
                "nat-dry-run" => NatDryRun.Run(rest),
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
            "  Inyección          : " +
            (version.InjectSupported
                ? "soportada (solo a petición explícita; " +
                  "ohfilterctl inject-test)"
                : "no soportada por este driver (hace falta 0.3+)"));
        Console.WriteLine(
            "  Consumo NAT        : " +
            (version.ConsumeSupported
                ? "soportado (apagado por defecto; lo enciende el " +
                  "servicio en modo red propia)"
                : "no soportado por este driver (hace falta 0.4+)"));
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
        bool force = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i].ToLowerInvariant();
            if (arg == "--force")
            {
                force = true;
            }
            else if (arg is "--seconds" or "-s" or "--max" or "-n")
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

        if (!NatActiveGuard.EnsureCaptureQueueFree("capture", force))
            return 1;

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
                // M-16: sin lease (--force) el NAT podria arrancar a
                // mitad de captura; si aparece, abortar en vez de
                // seguir robando paquetes ya consumidos. Con lease
                // retenido esto nunca salta.
                if (NatActiveGuard.NatBecameActive())
                {
                    Console.WriteLine(
                        "AVISO: el NAT propio acaba de arrancar; se " +
                        "aborta la captura para no robar paquetes a " +
                        "los clientes.");
                    break;
                }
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
            // Sin drenar si el NAT arrancó entretanto (M-16): esos
            // registros ya son del bucle NAT.
            if (shown < maxPackets && !NatActiveGuard.NatBecameActive())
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
                // M-16: nunca apagar la captura si el NAT arrancó
                // después (sin lease, --force); con lease, apaga y
                // libera la reserva en ese orden.
                if (NatActiveGuard.TurnOffCaptureIfSafe(device)
                    is { } offStatus)
                {
                    status = offStatus;
                }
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


    // --- Inyección de prueba --------------------------------------------------
    //
    // Inyecta dos tramas inocuas y se verifica a sí mismo con la
    // captura del propio driver (las tramas inyectadas se copian a
    // la cola igual que el tráfico ajeno):
    //  1. Hacia la red: ARP request broadcast tipo probe (IP origen
    //     0.0.0.0, no envenena cachés ni espera respuesta; con
    //     --arp-target pregunta por una IP concreta y la respuesta,
    //     si llega, también se ve en la captura).
    //  2. Hacia la pila local: ethertype experimental 0x88B5, que
    //     ningún protocolo local consume; se descarta en silencio.
    // Si la captura ya estaba encendida por otro proceso, este
    // comando la apaga al terminar: no lo corras a la vez que un
    // capture en otra ventana.

    private static int InjectTest(string[] args)
    {
        uint? ifIndex = null;
        byte[] arpTarget = { 0, 0, 0, 0 };
        bool force = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i].ToLowerInvariant();
            if (arg == "--force")
            {
                force = true;
            }
            else if (arg is "--if" or "--arp-target")
            {
                if (i + 1 >= args.Length)
                {
                    Console.WriteLine(
                        $"ERROR: {arg} espera un valor (ejemplo: " +
                        "inject-test --if 14 --arp-target 192.168.137.1).");
                    return 2;
                }
                if (arg == "--if")
                {
                    if (!uint.TryParse(args[i + 1], out uint value) ||
                        value == 0)
                    {
                        Console.WriteLine(
                            "ERROR: --if espera el IfIndex del " +
                            "adaptador (míralo con «counters»).");
                        return 2;
                    }
                    ifIndex = value;
                }
                else if (!System.Net.IPAddress.TryParse(
                             args[i + 1],
                             out System.Net.IPAddress? ip) ||
                         ip.AddressFamily !=
                             System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    Console.WriteLine(
                        "ERROR: --arp-target espera una IPv4 " +
                        "(ejemplo: --arp-target 192.168.137.1).");
                    return 2;
                }
                else
                {
                    arpTarget = ip.GetAddressBytes();
                }
                i++;
            }
            else
            {
                return UnknownOption(args[i], "inject-test");
            }
        }

        if (!NatActiveGuard.EnsureCaptureQueueFree("inject-test", force))
            return 1;

        using FilterDevice device = FilterDevice.Open();
        FilterVersion version = device.EnsureCompatible();
        if (!version.InjectSupported || !version.CaptureSupported)
        {
            Console.WriteLine(
                $"ERROR: el driver instalado ({version.DriverMajor}." +
                $"{version.DriverMinor}) no soporta inyección; hace " +
                "falta el 0.3 o superior. Instala el paquete nuevo " +
                "(driver\\packages\\listos\\package-full) y repite.");
            return 1;
        }

        CountersSnapshot counters = device.GetCounters();
        AdapterCounters? adapter = ifIndex is null
            ? counters.Adapters.FirstOrDefault(
                  a => a.State == 1 && a.LinkState == 1)
              ?? counters.Adapters.FirstOrDefault(a => a.State == 1)
            : counters.Adapters.FirstOrDefault(
                  a => a.IfIndex == ifIndex.Value);
        if (adapter is null)
        {
            Console.WriteLine(ifIndex is null
                ? "ERROR: ningún adaptador está activo (Running). " +
                  "Comprueba con «counters» y repite, o elige uno " +
                  "con --if N."
                : $"ERROR: no hay adaptador con IfIndex {ifIndex} " +
                  "(míralos con «counters»).");
            return 1;
        }
        if (adapter.State != 1)
        {
            Console.WriteLine(
                $"ERROR: el adaptador if{adapter.IfIndex} " +
                $"({adapter.DisplayName}) no está activo " +
                $"({adapter.Estado}); el driver rechaza inyectar " +
                "en adaptadores pausados.");
            return 1;
        }

        byte[] mac = ParseMac(adapter.MacAddress) ??
            new byte[] { 0x02, 0x4F, 0x48, 0x46, 0x49, 0x4E };
        byte[] arpFrame = BuildArpProbe(mac, arpTarget);
        byte[] upFrame = BuildExperimentalFrame(mac);

        Console.WriteLine(
            $"Adaptador: if{adapter.IfIndex} {adapter.DisplayName} " +
            $"MAC {adapter.MacAddress ?? "(desconocida, uso local)"}");
        Console.WriteLine(
            "Encendiendo captura para verificar la inyección...");
        device.SetCapture(enabled: true);
        try
        {
            device.ReadCapture(); // drenar lo que hubiera de antes

            InjectStatus down = device.Inject(
                Contract.InjectDirDown, adapter.IfIndex,
                adapter.NetLuid, arpFrame);
            Console.WriteLine(
                $"Inyectado hacia la red: ARP broadcast " +
                $"({arpFrame.Length} B). Totales del adaptador: " +
                $"inyectados {Num(down.Injected)}, " +
                $"fallidos {Num(down.Failed)}.");

            InjectStatus up = device.Inject(
                Contract.InjectDirUp, adapter.IfIndex,
                adapter.NetLuid, upFrame);
            Console.WriteLine(
                $"Inyectado hacia la pila local: EtherType 0x88B5 " +
                $"({upFrame.Length} B). Totales: inyectados " +
                $"{Num(up.Injected)}, fallidos {Num(up.Failed)}.");

            bool sawArp = false, sawUp = false, sawReply = false;
            DateTimeOffset deadline =
                DateTimeOffset.Now.AddSeconds(2);
            while (DateTimeOffset.Now < deadline &&
                   !(sawArp && sawUp))
            {
                // M-16: si el NAT arrancó entretanto (sin lease,
                // --force), dejar de drenar su cola.
                if (NatActiveGuard.NatBecameActive())
                {
                    Console.WriteLine(
                        "AVISO: el NAT propio acaba de arrancar; se " +
                        "deja de leer la cola de captura.");
                    break;
                }
                CaptureBatch batch = device.ReadCapture();
                foreach (CapturedPacket packet in batch.Packets)
                {
                    if (packet.IfIndex != adapter.IfIndex ||
                        packet.Data.Length < 14)
                        continue;
                    ushort etherType = (ushort)(
                        (packet.Data[12] << 8) | packet.Data[13]);
                    if (packet.IsTx && etherType == 0x0806 &&
                        packet.Data.AsSpan(6, 6).SequenceEqual(mac))
                    {
                        sawArp = true;
                        Console.WriteLine(
                            $"  captura TX #{packet.Sequence}: " +
                            CaptureSummary.Describe(packet));
                    }
                    else if (!packet.IsTx && etherType == 0x88B5)
                    {
                        sawUp = true;
                        Console.WriteLine(
                            $"  captura RX #{packet.Sequence}: " +
                            CaptureSummary.Describe(packet));
                    }
                    else if (!packet.IsTx && etherType == 0x0806 &&
                             packet.Data.Length >= 42 &&
                             packet.Data[21] == 2)
                    {
                        sawReply = true;
                        Console.WriteLine(
                            $"  captura RX #{packet.Sequence}: " +
                            CaptureSummary.Describe(packet) +
                            " (respuesta ARP real)");
                    }
                }
                if (batch.Packets.Count == 0)
                    Thread.Sleep(50);
            }

            Console.WriteLine();
            if (sawArp && sawUp)
            {
                Console.WriteLine(
                    "Inyección verificada: la captura vio el ARP " +
                    "saliente y la trama 0x88B5 entrante. El driver " +
                    "inyecta en las dos direcciones.");
                return 0;
            }
            Console.WriteLine(
                "AVISO: inyección aceptada por el driver pero la " +
                $"captura no lo confirmó todo (ARP saliente: " +
                $"{(sawArp ? "sí" : "no")}, 0x88B5 entrante: " +
                $"{(sawUp ? "sí" : "no")}" +
                $"{(sawReply ? ", respuesta ARP: sí" : "")}). " +
                "Puede ser cola de captura llena por tráfico real: " +
                "repite con menos tráfico y guarda esta salida.");
            return 1;
        }
        finally
        {
            // M-16: no apagar la captura si el NAT arrancó después
            // (sin lease, --force); con lease apaga y libera.
            try { NatActiveGuard.TurnOffCaptureIfSafe(device); }
            catch (FilterException) { /* se apaga sola al cerrar */ }
        }
    }

    private static byte[]? ParseMac(string? text)
    {
        if (text is null)
            return null;
        string[] parts = text.Split('-');
        if (parts.Length != 6)
            return null;
        var mac = new byte[6];
        for (int i = 0; i < 6; i++)
        {
            if (!byte.TryParse(parts[i],
                    System.Globalization.NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out mac[i]))
                return null;
        }
        return mac;
    }

    // ARP request broadcast tipo probe (RFC 5227): IP origen
    // 0.0.0.0, así no envenena cachés ajenas. Relleno hasta 60
    // bytes, el mínimo Ethernet sin FCS.
    private static byte[] BuildArpProbe(byte[] mac, byte[] targetIp)
    {
        var frame = new byte[60];
        for (int i = 0; i < 6; i++)
            frame[i] = 0xFF; // destino broadcast
        mac.CopyTo(frame.AsSpan(6));
        frame[12] = 0x08; frame[13] = 0x06; // EtherType ARP
        frame[14] = 0x00; frame[15] = 0x01; // hardware Ethernet
        frame[16] = 0x08; frame[17] = 0x00; // protocolo IPv4
        frame[18] = 6;    // longitud MAC
        frame[19] = 4;    // longitud IP
        frame[20] = 0x00; frame[21] = 0x01; // operación request
        mac.CopyTo(frame.AsSpan(22));       // MAC origen
        // IP origen 0.0.0.0 (probe): bytes 28..31 a cero.
        // MAC destino desconocida: bytes 32..37 a cero.
        targetIp.CopyTo(frame.AsSpan(38));  // IP destino
        return frame;
    }

    // Trama experimental 0x88B5 (rango IEEE para uso local) hacia
    // la pila local: ningún protocolo la consume.
    private static byte[] BuildExperimentalFrame(byte[] mac)
    {
        byte[] payload = Encoding.ASCII.GetBytes(
            "OpenHotspot inject-test");
        var frame = new byte[Math.Max(60, 14 + payload.Length)];
        mac.CopyTo(frame.AsSpan(0)); // destino: el propio adaptador
        new byte[] { 0x02, 0x4F, 0x48, 0x46, 0x49, 0x4E }
            .CopyTo(frame.AsSpan(6)); // origen local "OHFIN"
        frame[12] = 0x88; frame[13] = 0xB5;
        payload.CopyTo(frame.AsSpan(14));
        return frame;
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
        Console.WriteLine(
            "  ohfilterctl inject-test          inyecta un ARP " +
            "broadcast y una trama 0x88B5");
        Console.WriteLine(
            "                                   y se verifica con " +
            "la captura del driver");
        Console.WriteLine(
            "  ohfilterctl inject-test --if N --arp-target A.B.C.D");
        Console.WriteLine(
            "  ohfilterctl nat-dry-run [--seconds N] [--downstream-if N] " +
            "[--upstream-if N]");
        Console.WriteLine(
            "                                   clasifica/traduce NAT en " +
            "seco, sin inyectar");
        Console.WriteLine();
        Console.WriteLine(
            "El driver cuenta paquetes/bytes por adaptador y, solo si " +
            "se lo pides,");
        Console.WriteLine(
            "copia paquetes a una cola (capture) o inyecta una trama " +
            "(inject-test):");
        Console.WriteLine(
            "nunca modifica el tráfico ajeno");
        Console.WriteLine(
            "y todavía no hace NAT. Guía: docs\\FASE3-DRIVER-V0.md.");
    }
}
