# Motor NAT en modo usuario (T009, escalón 1: motor puro)

`src/OpenHotspot.Nat` es el motor NAPT IPv4 de Open Hotspot como
biblioteca pura: entra un paquete IPv4 completo y sale traducido o
descartado con motivo (`NatDropReason`). Sin sockets, sin driver, sin
NuGet y con reloj inyectable, así se prueba con tráfico sintético en
cualquier sistema antes de conectarlo a captura/inyección.

**Estado**: implementado el 2026-12-28, integrado captura → NAT →
inyección el mismo día y **validado en la PC de Leo esa noche**
(escalones A y B; Xbox con NAT abierta sin UPnP, ver
`docs/INTEGRACION-NAT.md`). Mapeos explícitos UPnP añadidos después
(`docs/UPNP.md`). ICS sigue siendo el modo por defecto.

## API

```csharp
var nat = new NatEngine(new NatOptions
{
    ExternalAddress = IPAddress.Parse("203.0.113.7"), // IP upstream
    InternalNetworkCidr = "192.168.138.0/24",          // opcional
});
NatResult r = nat.TranslateOutbound(paqueteIpv4DeCliente);
NatResult s = nat.TranslateInbound(paqueteIpv4DesdeUpstream);
// r.Translated / r.Packet / r.DropReason / r.Hairpin
nat.ExpireMappings();   // barrido de vencidos
nat.Statistics;         // mapeos, traducidos, descartes por motivo
```

La cabecera Ethernet no entra ni sale: la pone quien integra (el
servicio, al inyectar con el IOCTL 0x805 del driver 0.3).

## Decisiones

- **Mapeo endpoint-independent** (RFC 4787 REQ-1): un endpoint interno
  (IP:puerto + protocolo) reusa siempre el mismo puerto externo sea
  cual sea el destino. Es el comportamiento que los juegos y la Xbox
  premian con NAT abierta/moderada; el mapeo dependiente del destino
  es justo lo que da NAT estricta.
- **Filtrado dependiente de dirección**: entra tráfico de cualquier
  puerto de una IP a la que el cliente ya envió algo por ese mapeo;
  de IPs nunca contactadas, no. Los mapeos explícitos UPnP saltan
  este filtro (ver abajo).
- **Puerto externo**: se intenta preservar el interno (RFC 4787
  REQ-2); si está ocupado por otro mapeo del mismo protocolo, se
  asigna del rango efímero 49152–65535 con cursor secuencial. Nunca
  dos mapeos vivos comparten puerto externo+protocolo.
- **Hairpinning** (RFC 4787 REQ-9): un cliente que envía a la IP
  externa:puerto mapeado de otro cliente recibe el paquete traducido
  de vuelta a la red interna, marcado `Hairpin` para que quien
  integra lo inyecte hacia abajo y no hacia upstream.
- **Protocolos**: TCP, UDP e ICMP echo (el identificador hace de
  puerto). Otros protocolos y otros tipos ICMP (destination
  unreachable, time exceeded) se descartan contados en este escalón;
  traducir el paquete embebido en errores ICMP es trabajo posterior
  con sus tests.
- **Fragmentos IP**: descarte contado, nunca corrupción silenciosa.
  Reensamblar en el NAT es superficie de ataque; el tráfico real de
  clientes no fragmenta en la LAN. Si un día hace falta, se
  implementa con tests propios.
- **Timeouts** (configurables en `NatOptions`): UDP 300 s
  (RFC 4787 REQ-5 exige ≥120 s; 300 s es lo habitual en NAT
  domésticos y evita que sesiones de validación/Teredo/QUIC de un
  teléfono en reposo expiren entre sondas), ICMP 60 s (RFC 5508), TCP establecido 2 h,
  TCP transitorio (SYN sin completar) 4 min (RFC 5382), y 30 s tras
  RST o FIN de ambos lados. La expiración es perezosa al usar la
  tabla y por barrido explícito `ExpireMappings()`.
- **Checksums** IP y TCP/UDP/ICMP recalculados siempre completos,
  pseudo-cabecera incluida. UDP con checksum 0 a la entrada se acepta
  (válido en IPv4) y a la salida siempre sale calculado
  (0 calculado → 0xFFFF).
- **TTL** decrementado como en cualquier router; TTL ≤ 1 se descarta.
- **Parser defensivo**: versión, IHL, longitud total, longitudes
  UDP/TCP, checksum de cabecera IP. Ningún paquete malformado lanza
  excepción: descarte contado por motivo.
- **Límites**: máximo de mapeos configurable (defecto 16384); al
  llenarse se intenta expirar vencidos antes de descartar
  `TableFull`.
- **Hilos**: un lock interno serializa el motor. Si la integración
  necesita más rendimiento, se medirá con tráfico real antes de
  complicar el diseño.

## Tests

```powershell
dotnet run --project tests/OpenHotspot.Nat.Tests -c Release
```

Ejecutable de consola sin NuGet (mismo patrón que DHCP/DNS), sale con
código 0 si todo pasa. El builder de paquetes y el verificador de
checksums de los tests son implementaciones independientes de las del
motor. Cobertura: ida y vuelta UDP/TCP/ICMP, preservación y colisión
de puertos entre dos clientes, mapeo endpoint-independent, filtrado
dependiente de dirección, hairpinning en ambos sentidos, timeouts
con reloj falso (UDP, TCP SYN/establecido/FIN/RST), opciones IP,
payload impar, checksum UDP cero, malformados, fragmentados, límite
de tabla.

## Mapeos explícitos (UPnP)

`AddExplicitMapping`/`DeleteExplicitMapping`/`ListExplicitMappings`:
un endpoint interno queda alcanzable desde cualquier IP externa en
el puerto pedido (o asignado si se pide 0) durante un lease. Salta
el filtrado dependiente de dirección; el tráfico ni alarga ni acorta
el lease; el saliente del mismo endpoint reusa el puerto explícito;
conflicto si otro endpoint vivo usa ese puerto externo/protocolo.
Quien integra ensancha el rango de consumo del driver si el puerto
cae por debajo del rango dedicado (Xbox 3074, ver `docs/UPNP.md`).

## Qué no hace todavía

- Sin IPv6, sin ALG
  (FTP/SIP no se reescriben), sin reensamblado de fragmentos, sin
  traducción de errores ICMP con paquete embebido.
- La IP externa es fija por configuración; quien integra la toma
  del adaptador upstream al arrancar. Si cambia a mitad de sesión,
  los mapeos mueren y hay que reiniciar el hotspot (detección y
  recreación automática: trabajo posterior).
