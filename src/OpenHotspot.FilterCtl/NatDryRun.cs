// ohfilterctl nat-dry-run — escalon A de la integracion captura ->
// NAT -> inyeccion (T010/T011): observa y traduce EN SECO.
//
// Enciende solo la captura (nunca el consumo, nunca inyecta), pasa
// cada trama por el mismo clasificador/router que usara el servicio
// en modo red propia y registra que habria inyectado. Con ICS dando
// internet como siempre, valida clasificacion y traduccion saliente
// con trafico real sin ningun riesgo para la red: si esto clasifica
// mal, se ve aqui y no con el telefono sin internet.
//
// Limite honesto: las respuestas entrantes las sigue recibiendo ICS
// (puertos suyos, fuera del rango NAT dedicado), asi que la ruta
// entrante apenas se ejercita aqui; la valida el escalon B con un
// cliente de prueba. Los tests sinteticos cubren ambas direcciones.

using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using OpenHotspot.Nat;

namespace OpenHotspot.FilterCtl;

internal static class NatDryRun
{
    public static int Run(string[] args)
    {
        int seconds = 30;
        uint? downstreamIf = null;
        uint? upstreamIf = null;
        bool force = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i].ToLowerInvariant();
            if (arg == "--force")
            {
                force = true;
            }
            else if (arg is "--seconds" or "--downstream-if" or "--upstream-if")
            {
                if (i + 1 >= args.Length
                    || !uint.TryParse(args[i + 1], out uint value) || value == 0)
                {
                    Console.WriteLine(
                        $"ERROR: {arg} espera un numero positivo " +
                        "(ejemplo: nat-dry-run --seconds 30).");
                    return 2;
                }
                if (arg == "--seconds") seconds = (int)Math.Min(value, 3600);
                else if (arg == "--downstream-if") downstreamIf = value;
                else upstreamIf = value;
                i++;
            }
            else
            {
                Console.WriteLine(
                    $"ERROR: opcion no reconocida para «nat-dry-run»: «{args[i]}».");
                return 2;
            }
        }

        if (!NatActiveGuard.EnsureCaptureQueueFree("nat-dry-run", force))
            return 1;

        using FilterDevice device = FilterDevice.Open();
        FilterVersion version = device.EnsureCompatible();
        if (!version.CaptureSupported)
        {
            Console.WriteLine(
                $"ERROR: el driver instalado ({version.DriverMajor}." +
                $"{version.DriverMinor}) no soporta captura; hace falta " +
                "el 0.2 o superior (para la integracion completa, 0.4).");
            return 1;
        }

        CountersSnapshot counters = device.GetCounters();
        // Autodetección: puede haber varios adaptadores virtuales
        // Wi-Fi Direct en marcha (en el PC de Leo, if18 sin uso e
        // if16 con el AP real; el primero de la lista era el
        // equivocado y el dry-run no clasificaba nada). Gana el que
        // tiene IP IPv4 real (la gateway del hotspot, no APIPA) y,
        // a igualdad, el de más tráfico.
        AdapterCounters? downstream = downstreamIf is { } dIf
            ? counters.Adapters.FirstOrDefault(a => a.IfIndex == dIf)
            : counters.Adapters
                .Where(a => a.State == 1 && a.InstanceName.Contains(
                    "Wi-Fi Direct", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a =>
                    // State==1 es el filtro NDIS en marcha, no enlace:
                    // el AP real tiene LinkState conectado e IP gateway.
                    (a.LinkState == 1 ? 4 : 0)
                    + (NicByIfIndex(a.IfIndex)?.Address is not null ? 2 : 0)
                    + (NicByIfIndex(a.IfIndex)?.Address?.GetAddressBytes()[3]
                        == 1 ? 1 : 0))
                .ThenByDescending(a => a.RxPackets + a.TxPackets)
                .FirstOrDefault();
        if (downstream is null)
        {
            Console.WriteLine(
                "ERROR: no se encontro el adaptador virtual del AP " +
                "(Wi-Fi Direct). Arranca primero el hotspot en modo ICS, " +
                "mira los adaptadores con «counters» y repite con " +
                "--downstream-if N.");
            PrintAdapters(counters);
            return 1;
        }

        // Upstream: el adaptador con puerta de enlace IPv4 que no es
        // el downstream (o el indicado con --upstream-if).
        AdapterCounters? upstream = null;
        NicInfo? upstreamNic = null;
        foreach (AdapterCounters candidate in counters.Adapters
                     .Where(a => a.State == 1
                                 && a.IfIndex != downstream.IfIndex
                                 && (upstreamIf is null
                                     || a.IfIndex == upstreamIf.Value))
                     .OrderByDescending(a => a.LinkState == 1)
                     .ThenByDescending(a =>
                         NicByIfIndex(a.IfIndex)?.Gateway is not null)
                     .ThenByDescending(a => a.RxPackets + a.TxPackets))
        {
            NicInfo? nic = NicByIfIndex(candidate.IfIndex);
            if (nic?.Gateway is not null && nic.Address is not null)
            {
                upstream = candidate;
                upstreamNic = nic;
                break;
            }
            if (upstreamIf is not null && nic?.Address is not null)
            {
                upstream = candidate;
                upstreamNic = nic;
                break;
            }
        }
        if (upstream is null || upstreamNic?.Address is null)
        {
            Console.WriteLine(
                "ERROR: no se encontro adaptador upstream con IPv4 y " +
                "puerta de enlace. Mira «counters» y repite con " +
                "--upstream-if N.");
            PrintAdapters(counters);
            return 1;
        }

        NicInfo? downstreamNic = NicByIfIndex(downstream.IfIndex);
        if (downstreamNic?.Address is null)
        {
            // Sin IP gateway real en el adaptador elegido, asumir
            // 192.168.138.1 enmascaraba elegir el adaptador equivocado.
            Console.WriteLine(
                $"ERROR: el adaptador downstream if{downstream.IfIndex} " +
                $"«{downstream.DisplayName}» no tiene IPv4 (¿no es el AP " +
                "en marcha?). Arranca el hotspot en modo ICS, mira " +
                "«counters» y fuerza con --downstream-if N.");
            PrintAdapters(counters);
            return 1;
        }
        IPAddress gateway = downstreamNic.Address;
        IPAddress external = upstreamNic.Address;
        byte[] downstreamMac = ParseMac(downstream.MacAddress)
            ?? new byte[] { 0x02, 0x00, 0x00, 0x00, 0x00, 0x01 };
        byte[] upstreamMac = ParseMac(upstream.MacAddress)
            ?? new byte[] { 0x02, 0x00, 0x00, 0x00, 0x00, 0x02 };

        // MAC del siguiente salto: ARP real si responde; si no, una
        // ficticia (en seco no se inyecta, solo clasifica).
        byte[]? gatewayMac = upstreamNic.Gateway is { } gw
            ? ResolveArp(gw)
            : null;
        bool dummyNeighbor = gatewayMac is null;
        gatewayMac ??= new byte[] { 0x02, 0x00, 0x00, 0x00, 0x00, 0xFE };

        string internalCidr = CidrOf(gateway, IPAddress.Parse("255.255.255.0"));
        var nat = new NatEngine(new NatOptions
        {
            ExternalAddress = external,
            InternalNetworkCidr = internalCidr,
            PreserveExternalPort = false,
            PortRangeStart = 32768,
            PortRangeEnd = 49151,
        });
        var router = new NatFrameRouter(new NatRouterConfig
        {
            GatewayAddress = gateway,
            InternalNetworkCidr = internalCidr,
            ExternalAddress = external,
            UpstreamNetworkCidr = CidrOf(external, upstreamNic.Mask),
            UpstreamGateway = upstreamNic.Gateway,
            DownstreamIfIndex = downstream.IfIndex,
            DownstreamNetLuid = downstream.NetLuid,
            DownstreamMac = downstreamMac,
            UpstreamIfIndex = upstream.IfIndex,
            UpstreamNetLuid = upstream.NetLuid,
            UpstreamMac = upstreamMac,
        }, nat, _ => gatewayMac);

        Console.WriteLine("NAT en seco (escalon A): clasifica y traduce, NO inyecta,");
        Console.WriteLine("NO consume originales; ICS sigue dando internet igual.");
        Console.WriteLine(
            $"  AP (downstream): if{downstream.IfIndex} «{downstream.DisplayName}» " +
            $"gateway {gateway} red {internalCidr}");
        Console.WriteLine(
            $"  Upstream:        if{upstream.IfIndex} «{upstream.DisplayName}» " +
            $"IP {external} puerta {upstreamNic.Gateway?.ToString() ?? "-"}");
        if (dummyNeighbor)
            Console.WriteLine(
                "  Nota: la puerta upstream no respondio ARP; se usa una MAC " +
                "ficticia (en seco da igual, no se inyecta nada).");
        Console.WriteLine(
            $"Capturando {seconds} s: navega con el telefono conectado al " +
            "hotspot ICS. Ctrl+C para parar.");

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        CaptureStatus status = device.SetCapture(enabled: true);
        long droppedBaseline = (long)status.Dropped;
        int samples = 0;
        DateTimeOffset deadline = DateTimeOffset.Now.AddSeconds(seconds);
        DateTimeOffset nextReport = DateTimeOffset.Now.AddSeconds(5);
        try
        {
            while (!cancel.IsCancellationRequested
                   && DateTimeOffset.Now < deadline)
            {
                CaptureBatch batch = device.ReadCapture();
                status = batch.Status;
                foreach (CapturedPacket packet in batch.Packets)
                {
                    RouteDecision decision = router.Process(new CapturedFrame(
                        packet.IsTx ? CapturedDirection.Tx : CapturedDirection.Rx,
                        packet.IfIndex, packet.NetLuid, packet.Data,
                        packet.Truncated));
                    if (samples < 15
                        && decision.Kind is RouteDecisionKind.InjectUpstream
                            or RouteDecisionKind.InjectDownstream)
                    {
                        samples++;
                        Console.WriteLine(
                            $"  habria inyectado {decision.Kind} " +
                            $"{decision.FrameToInject!.Length} B " +
                            $"({CaptureSummary.Describe(packet)})");
                    }
                }
                if (DateTimeOffset.Now >= nextReport)
                {
                    PrintStats(router, status, droppedBaseline);
                    nextReport = DateTimeOffset.Now.AddSeconds(5);
                }
                if (batch.Packets.Count == 0)
                    Thread.Sleep(20);
            }
        }
        finally
        {
            try { status = device.SetCapture(enabled: false); }
            catch (FilterException ex)
            {
                Console.WriteLine(
                    $"AVISO: no se pudo apagar la captura ({ex.Message}). " +
                    "Se apagara sola al cerrarse este proceso.");
            }
        }

        Console.WriteLine();
        Console.WriteLine("=== Resultado del escalon A (en seco) ===");
        PrintStats(router, status, droppedBaseline);
        NatRouterStatistics stats = router.Statistics;
        if (stats.InjectedUpstream > 0)
        {
            Console.WriteLine(
                "OK: la clasificacion y la traduccion saliente funcionan con " +
                "trafico real. El siguiente escalon es el B (red propia con " +
                "un cliente de prueba); las respuestas entrantes las sigue " +
                "recibiendo ICS aqui, por eso apenas se ven en seco.");
            return 0;
        }
        Console.WriteLine(
            "SIN TRAFICO DE CLIENTE CLASIFICADO: comprueba que el telefono " +
            "esta conectado a ESTE hotspot (modo ICS) y navegando durante la " +
            "captura, y que downstream/upstream son los adaptadores " +
            "correctos (mira «counters»; fuerza con --downstream-if / " +
            "--upstream-if). No sigas al escalon B hasta ver «habria " +
            "inyectado InjectUpstream».");
        return 1;
    }

    private static void PrintStats(
        NatFrameRouter router, CaptureStatus capture, long droppedBaseline)
    {
        NatRouterStatistics r = router.Statistics;
        NatStatistics n = router.Nat.Statistics;
        Console.WriteLine(
            $"  vistas {r.Seen}, habria inyectado up {r.InjectedUpstream} / " +
            $"down {r.InjectedDownstream} (hairpin {r.Hairpin}), mapeos " +
            $"{n.ActiveMappings}, ignoradas host {r.IgnoredHost} / local " +
            $"{r.IgnoredLocal} / ajenas {r.IgnoredForeign}, descartes NAT " +
            $"{r.DroppedByNat}, vecino desconocido {r.DroppedNeighborUnknown}, " +
            $"malformadas {r.DroppedMalformed}, captura perdida " +
            $"{(long)capture.Dropped - droppedBaseline}.");
    }

    private static void PrintAdapters(CountersSnapshot counters)
    {
        Console.WriteLine("Adaptadores que ve el driver:");
        foreach (AdapterCounters a in counters.Adapters)
            Console.WriteLine(
                $"  if{a.IfIndex} «{a.DisplayName}» {a.Estado} {a.Enlace}");
    }

    private sealed record NicInfo(
        IPAddress? Address, IPAddress Mask, IPAddress? Gateway);

    private static NicInfo? NicByIfIndex(uint ifIndex)
    {
        foreach (NetworkInterface nic in
                 NetworkInterface.GetAllNetworkInterfaces())
        {
            IPInterfaceProperties props = nic.GetIPProperties();
            if (props.GetIPv4Properties()?.Index != (int)ifIndex)
                continue;
            UnicastIPAddressInformation? unicast = props.UnicastAddresses
                .FirstOrDefault(a =>
                    a.Address.AddressFamily
                        == System.Net.Sockets.AddressFamily.InterNetwork
                    && !a.Address.ToString().StartsWith("169.254."));
            IPAddress? gateway = props.GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a =>
                    a.AddressFamily
                        == System.Net.Sockets.AddressFamily.InterNetwork);
            return new NicInfo(
                unicast?.Address,
                unicast?.IPv4Mask ?? IPAddress.Parse("255.255.255.0"),
                gateway);
        }
        return null;
    }

    private static string CidrOf(IPAddress ip, IPAddress mask)
    {
        byte[] i = ip.GetAddressBytes();
        byte[] m = mask.GetAddressBytes();
        int bits = m.Sum(b => System.Numerics.BitOperations.PopCount((uint)b));
        return $"{i[0] & m[0]}.{i[1] & m[1]}.{i[2] & m[2]}.{i[3] & m[3]}/{bits}";
    }

    private static byte[]? ParseMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return null;
        string hex = mac.Replace("-", "").Replace(":", "");
        if (hex.Length != 12) return null;
        try { return Convert.FromHexString(hex); }
        catch (FormatException) { return null; }
    }

    private static byte[]? ResolveArp(IPAddress ip)
    {
        var mac = new byte[6];
        int length = mac.Length;
        uint dest = BitConverter.ToUInt32(ip.GetAddressBytes(), 0);
        return SendARP(dest, 0, mac, ref length) == 0 && length == 6
            ? mac
            : null;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern int SendARP(
        uint destIp, uint srcIp, byte[] macAddress, ref int macAddressLength);
}
