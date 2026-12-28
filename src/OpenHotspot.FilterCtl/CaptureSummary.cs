// Resumen legible de una trama capturada por ohfilter.sys
// (ohfilterctl capture): Ethernet (+VLAN), IPv4/IPv6, TCP/UDP/ICMP y
// ARP. Solo lee cabeceras con comprobación de límites en cada paso:
// una trama truncada o rara produce un resumen parcial, nunca una
// excepción. No es un dissector completo (eso sería Wireshark); es
// lo justo para comprobar en la PC de Leo que la captura ve el
// tráfico correcto antes de construir el NAT sobre ella.

using System.Buffers.Binary;
using System.Net;

namespace OpenHotspot.FilterCtl;

internal static class CaptureSummary
{
    public static string Describe(CapturedPacket packet)
    {
        ReadOnlySpan<byte> frame = packet.Data;
        if (frame.Length < 14)
            return $"trama corta ({packet.OriginalLength} bytes)";

        string dst = Mac(frame[0..6]);
        string src = Mac(frame[6..12]);
        ushort etherType = BinaryPrimitives.ReadUInt16BigEndian(frame[12..]);
        int offset = 14;

        // Etiqueta VLAN 802.1Q (puede venir una; si hay más, el
        // resumen lo dice y no sigue despelando).
        if (etherType == 0x8100 && frame.Length >= 18)
        {
            ushort tci = BinaryPrimitives.ReadUInt16BigEndian(frame[14..]);
            etherType = BinaryPrimitives.ReadUInt16BigEndian(frame[16..]);
            offset = 18;
            return $"{src} -> {dst} VLAN {tci & 0x0FFF} " +
                   DescribePayload(etherType, frame[offset..]);
        }

        return $"{src} -> {dst} " +
               DescribePayload(etherType, frame[offset..]);
    }

    private static string DescribePayload(
        ushort etherType, ReadOnlySpan<byte> payload) => etherType switch
    {
        0x0800 => DescribeIPv4(payload),
        0x86DD => DescribeIPv6(payload),
        0x0806 => DescribeArp(payload),
        _ => $"EtherType 0x{etherType:X4}",
    };

    private static string DescribeIPv4(ReadOnlySpan<byte> ip)
    {
        if (ip.Length < 20)
            return "IPv4 (cabecera truncada)";
        int ihl = (ip[0] & 0x0F) * 4;
        if (ihl < 20 || ip.Length < ihl)
            return "IPv4 (IHL inválido)";
        byte protocol = ip[9];
        string src = new IPAddress(ip[12..16]).ToString();
        string dst = new IPAddress(ip[16..20]).ToString();
        return $"IPv4 {src} -> {dst} " +
               DescribeTransport(protocol, ip[ihl..], icmpV6: false);
    }

    private static string DescribeIPv6(ReadOnlySpan<byte> ip)
    {
        if (ip.Length < 40)
            return "IPv6 (cabecera truncada)";
        byte next = ip[6];
        string src = new IPAddress(ip[8..24]).ToString();
        string dst = new IPAddress(ip[24..40]).ToString();
        // Sin despelar cabeceras de extensión: si Next Header no es
        // TCP/UDP/ICMPv6, DescribeTransport lo nombra por número.
        return $"IPv6 {src} -> {dst} " +
               DescribeTransport(next, ip[40..], icmpV6: true);
    }

    private static string DescribeTransport(
        byte protocol, ReadOnlySpan<byte> segment, bool icmpV6)
    {
        switch (protocol)
        {
            case 6: // TCP
            {
                if (segment.Length < 14)
                    return "TCP (truncado)";
                ushort src = BinaryPrimitives.ReadUInt16BigEndian(segment);
                ushort dst =
                    BinaryPrimitives.ReadUInt16BigEndian(segment[2..]);
                byte flags = segment[13];
                string flagText = string.Concat(
                    (flags & 0x02) != 0 ? "S" : "",
                    (flags & 0x10) != 0 ? "A" : "",
                    (flags & 0x01) != 0 ? "F" : "",
                    (flags & 0x04) != 0 ? "R" : "",
                    (flags & 0x08) != 0 ? "P" : "");
                return flagText.Length > 0
                    ? $"TCP {src} -> {dst} [{flagText}]"
                    : $"TCP {src} -> {dst}";
            }
            case 17: // UDP
            {
                if (segment.Length < 4)
                    return "UDP (truncado)";
                ushort src = BinaryPrimitives.ReadUInt16BigEndian(segment);
                ushort dst =
                    BinaryPrimitives.ReadUInt16BigEndian(segment[2..]);
                return $"UDP {src} -> {dst}";
            }
            case 1 when !icmpV6: // ICMP
                return segment.Length >= 2
                    ? $"ICMP tipo {segment[0]} código {segment[1]}"
                    : "ICMP (truncado)";
            case 58 when icmpV6: // ICMPv6
                return segment.Length >= 2
                    ? $"ICMPv6 tipo {segment[0]} código {segment[1]}"
                    : "ICMPv6 (truncado)";
            default:
                return $"proto {protocol}";
        }
    }

    private static string DescribeArp(ReadOnlySpan<byte> arp)
    {
        // ARP Ethernet/IPv4: operación en +6, IPs en +14 y +24.
        if (arp.Length < 28)
            return "ARP (truncado)";
        ushort op = BinaryPrimitives.ReadUInt16BigEndian(arp[6..]);
        string sender = new IPAddress(arp[14..18]).ToString();
        string target = new IPAddress(arp[24..28]).ToString();
        return op switch
        {
            1 => $"ARP ¿quién tiene {target}? (pregunta {sender})",
            2 => $"ARP {sender} está en esta MAC (responde a {target})",
            _ => $"ARP op {op} {sender} -> {target}",
        };
    }

    private static string Mac(ReadOnlySpan<byte> mac) =>
        string.Join("-", mac.ToArray().Select(b => b.ToString("X2")));
}
