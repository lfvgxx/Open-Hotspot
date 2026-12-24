# Fase «red propia» — DHCP/DNS propios con WinNAT (experimental)

Modo de red alternativo al ICS estable: Open Hotspot reparte las IPs con
su propio servidor DHCP (nombre de dispositivo por opción 12, reservas
MAC→IP, pool configurable) y resuelve el DNS con su propio servidor
(caché, bloqueo por lista estilo Pi-hole, estadísticas), usando **WinNAT**
(`New-NetNat`) como NAT interino hasta el driver propio de la fase 3.

La decisión viene del **spike D** ([SPIKE-D.md](SPIKE-D.md)): ICS como
NAT pelado sin su DHCP/DNS no tiene vía soportada, así que la única
opción sin driver es WinNAT, con condiciones. Este modo es **opt-in y
experimental**: el modo por defecto sigue siendo ICS, intacto, y volver
a él es un clic (o `ohctl mode ics`).

## Qué hace exactamente al arrancar

Preflight completo **antes de tocar nada** (si algo falla, no se ha
modificado el PC):

1. Ajustes válidos, administrador/servicio, upstream con puerta de enlace.
2. ICS no activo en ninguna conexión (su DHCP/DNS competiría con los
   nuestros; detén antes el hotspot en modo ICS o el hotspot móvil).
3. La subred propia (gateway /24, por defecto `192.168.138.0/24`, la
   misma que ya usa ICS en el PC de Leo) no choca con la del upstream.
4. **Puerta 1 del spike D**: el proveedor WinNAT responde
   (`Get-NetNat`). Si no, error accionable: falta Hyper-V.
5. **Puerta 2**: no existe ningún NAT ajeno (WSL2/Docker/Default Switch).
   Windows solo admite un prefijo NAT por host y **jamás se borra un NAT
   ajeno**. Si existe el nuestro (`OpenHotspot`, mismo prefijo) se adopta.
6. La ruta por defecto del PC sale por el upstream elegido (WinNAT no
   fija el upstream como ICS: los clientes salen por la ruta por defecto).

Después, en este orden, registrando cada paso en el log:

7. AP Wi-Fi Direct legacy (igual que en modo ICS) y localización del
   adaptador virtual downstream.
8. **Puerta 3**: si tras arrancar el AP hay escucha en UDP 67 o UDP/TCP
   53 (DHCP standalone de ICS), se para el servicio `SharedAccess`
   durante la sesión (sin cambiar su tipo de inicio), se comprueba que
   el AP sobrevive y que los puertos quedan libres. Si el AP muere al
   parar SharedAccess, rollback completo y veredicto: no viable en ese
   equipo. Mientras dure la sesión no habrá hotspot móvil de Windows ni
   red WSL2 nueva.
9. IP gateway estática en el downstream, forwarding IPv4 activado en
   downstream y upstream (guardando el valor previo de cada uno), NAT
   WinNAT `OpenHotspot` para el prefijo, y reglas de firewall propias
   `OpenHotspot-DHCP` (UDP 67, solo adaptador del hotspot),
   `OpenHotspot-DNS-UDP`/`OpenHotspot-DNS-TCP` (53, solo subred y
   adaptador del hotspot). Todo queda anotado en
   `%ProgramData%\OpenHotspot\own-network-state.json`.
10. DNS propio en la gateway (53 UDP+TCP) y DHCP propio anunciando la
    gateway como puerta de enlace **y** como DNS. El hostname de la
    opción 12 alimenta el nombre visible del cliente (pisa el detectado
    por mDNS/NetBIOS, nunca el personalizado).

Al detener (o si el arranque falla a mitad) se deshace **todo en orden
inverso**: DHCP/DNS, reglas de firewall, NAT, forwarding a su valor
previo, IP gateway si la pusimos nosotros, SharedAccess si lo paramos, y
por último el AP. Si el servicio muere o el PC se reinicia con el modo
activo, el siguiente arranque del servicio reconcilia el estado
persistente y deshace lo que quede. **No se toca el registro**: ni
`SharedAccess\Parameters` ni `IPEnableRouter`.

Implementación: no hay API Win32 documentada para NetNat y
`System.Management` es NuGet, así que `WinNatManager` invoca
`powershell.exe` con **scripts constantes** y parámetros por variables
de entorno (nunca interpolados en el código: sin inyección posible).
Crear instancias CIM `MSFT_NetNat` a mano con `Put_` es indocumentado y
frágil; los cmdlets son la superficie que Microsoft documenta.

## Requisitos

- Windows 10/11 **Pro** (o Enterprise) x64 con adaptador Wi-Fi Direct,
  como hasta ahora, y el servicio Open Hotspot instalado (o la app/CLI
  elevados en modo directo: también funciona, pero cerrar la app apaga
  el hotspot y deshace la red propia).
- **Hyper-V activado** para que exista el proveedor NetNat, salvo que ya
  responda por otra característica. Comprobación (PowerShell como
  administrador):

  ```powershell
  Get-NetNat
  ```

  - Si responde (aunque sea sin resultados): listo, no hay que activar
    nada.
  - Si falla con «Invalid class» o similar: falta el proveedor. Activar
    Hyper-V es decisión de Leo: «Activar o desactivar las
    características de Windows» → Hyper-V (exige edición Pro,
    virtualización activada en BIOS y **reinicio**; puede crear el
    Default Switch y afectar a otros hipervisores/emuladores). En
    Windows Home no está disponible: este modo nunca será el único.
- Sin otro NAT WinNAT en uso (WSL2, Docker Desktop, Default Switch).
  Compruébalo en la misma foto: si `Get-NetNat` devuelve algo que no sea
  `OpenHotspot`, ese NAT bloquea el modo mientras exista.

## Ajustes (app, CLI e IPC)

En la app: selector «Modo de red» y panel de red propia. En CLI:
`ohctl mode [ics|own]`, `ohctl start --mode own`, `ohctl dns stats|reload`,
`ohctl leases`, `ohctl reserve MAC [IP] [--name Nombre]`,
`ohctl unreserve MAC`. Todo persiste en `settings.json` con campos
aditivos (un archivo antiguo carga en modo ICS sin migración):

| Ajuste | Defecto | Notas |
|---|---|---|
| Modo de red | ICS | Red propia = experimental |
| IP gateway | `192.168.138.1` | Subred siempre su /24; debe ser privada y no chocar con el upstream |
| Pool DHCP | automático `.100`–`.200` | Inicio/fin opcionales dentro de la subred |
| Reservas MAC→IP | ninguna | Botón «Reservar IP» en la fila del cliente o `ohctl reserve`; se aplican en el **próximo arranque** en red propia |
| DNS upstream | automático | El de la conexión upstream; si no anuncia ninguno, `1.1.1.1`/`8.8.8.8`. Manual: lista IPv4 |
| Bloqueo DNS | activado, sin lista | Sin archivo no se bloquea nada |
| Respuesta de bloqueo | NXDOMAIN | O `0.0.0.0` estilo hosts |
| Archivo de lista | ninguno | Formato hosts; ejemplo en `docs/ejemplos/dns-bloqueo-ejemplo.txt`. «Recargar lista» lo recarga en caliente |
| Dominio local | `home.arpa` | Se anuncia por DHCP y `gateway.home.arpa` resuelve a la gateway. Vacío = ninguno |

Las estadísticas DNS (consultas, bloqueadas, caché, reenviadas,
SERVFAIL) se ven en el panel de la app y con `ohctl dns stats`; las
concesiones vigentes con `ohctl leases`.

## Prueba paso a paso (puertas del spike D)

Con tiempo, el móvil como cliente de prueba y, si puede ser, primero con
upstream USB tethering (el caso «seguro») y después en modo repetidor
Wi-Fi. Antes de la primera prueba: punto de restauración de Windows.

### 0. Foto inicial (no se toca nada)

PowerShell como administrador:

```powershell
ipconfig /all
Get-NetAdapter | Format-Table Name, InterfaceDescription, Status, ifIndex
Get-NetIPInterface -AddressFamily IPv4 | Format-Table InterfaceAlias, ifIndex, Forwarding, ConnectionState
Get-NetRoute -DestinationPrefix 0.0.0.0/0
Get-Service SharedAccess, icssvc, hns, winnat -ErrorAction SilentlyContinue
sc.exe qc SharedAccess
reg.exe query "HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters"
Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All, VirtualMachinePlatform
Get-NetNat            # puede fallar: anotar el error exacto
```

- `Get-NetNat` devuelve un NAT ajeno → **parar aquí** (puerta 2): no
  borrarlo; decidir si ese NAT es prescindible o seguir en ICS.
- `Get-NetNat` falla («Invalid class») → puerta 1: decisión de activar
  Hyper-V con reinicio o seguir en ICS.
- Guardar la salida: es la foto contra la que comparar el rollback.

### 1. Arrancar en red propia

1. Detener el hotspot si estaba en modo ICS.
2. En la app, «Modo de red» → «Red propia (experimental)». Dejar la
   gateway `192.168.138.1` y el pool automático. Para probar el bloqueo,
   poner como lista de bloqueo `docs\ejemplos\dns-bloqueo-ejemplo.txt`
   (ruta absoluta) con el bloqueo activado.
3. «Iniciar hotspot». Debe quedar activo; el detalle de estado dice
   «red propia (gateway 192.168.138.1, DHCP sí, DNS sí)». Si falla, el
   mensaje y el log (`%ProgramData%\OpenHotspot\logs`) dicen en qué
   puerta/paso, y todo debe haber quedado revertido.
4. Comprobar en PowerShell: `Get-NetNat` muestra `OpenHotspot`
   `192.168.138.0/24`; `Get-NetFirewallRule -Name OpenHotspot-*` muestra
   las tres reglas.

### 2. Cliente real

1. Reconectar el celular a la red. Debe recibir IP **nuestra**
   (`192.168.138.100`–`.200`), gateway y DNS `192.168.138.1`
   (comprobar en los detalles Wi-Fi del móvil).
2. En la app, el cliente aparece con su **nombre visible** (hostname
   DHCP) sin renombrarlo a mano. `ohctl leases` muestra la concesión.
3. Navegar de verdad: web, vídeo/llamada (UDP sostenido), descarga
   grande. El PC debe seguir navegando por el upstream.
4. Bloqueo DNS: desde el móvil (o con una app de terminal/DNS),
   `ads.ejemplo.test` **no** debe resolver y un dominio legítimo sí.
   `ohctl dns stats` debe contar bloqueadas. Ojo: si el móvil usa DNS
   privado (DoH/DoT) puede saltarse el bloqueo; ver limitaciones.
5. Repetir con el otro upstream (repetidor Wi-Fi si primero fue USB):
   mismo resultado esperado, vigilando caídas del enlace estación.

### 3. Reserva y ciclo de vida

1. En la fila del celular, «Reservar IP» (o `ohctl reserve <MAC>`).
2. Detener el hotspot, **reiniciar el servicio** (`sc.exe stop
   OpenHotspot` / `sc.exe start OpenHotspot` como administrador) y
   arrancar de nuevo en red propia. Reconectar el celular: debe recibir
   **la IP reservada**, aunque esté fuera del pool.
3. Parar y rearrancar el modo dos veces; dos clientes a la vez.
4. (Opcional, con cuidado) Matar el proceso del servicio con el modo
   activo y rearrancarlo: al iniciar debe reconciliar y retirar NAT,
   reglas y forwarding huérfanos, y restaurar SharedAccess si lo paró.

### 4. Vuelta atrás (siempre, también si todo fue bien)

1. Detener el hotspot. Comprobar: `Get-NetNat` queda como en la foto
   inicial (sin `OpenHotspot`), no quedan reglas `OpenHotspot-*`,
   `Get-NetIPInterface` muestra el forwarding como al principio,
   SharedAccess en marcha (`Get-Service SharedAccess`).
2. Cambiar a modo ICS en la app y arrancar: el celular recibe IP
   `192.168.138.x` y navega **como antes de la prueba**. La clave
   `SharedAccess\Parameters` coincide con la foto inicial (no se tocó).

Si alguna puerta falla, el modo se queda experimental/no viable en ese
PC y el estable sigue siendo ICS hasta el driver (fase 3). Anotar el
resultado en `docs/decisiones.md`.

## Reversión manual de emergencia

Si algo queda raro y la app/servicio no pueden deshacerlo (PowerShell
como administrador, en este orden; cada paso es idempotente):

```powershell
Remove-NetNat -Name OpenHotspot -Confirm:$false -ErrorAction SilentlyContinue
Remove-NetFirewallRule -Name OpenHotspot-DHCP, OpenHotspot-DNS-UDP, OpenHotspot-DNS-TCP -ErrorAction SilentlyContinue
# Forwarding a su valor previo (mira la foto inicial; si no la tienes,
# Disabled es lo normal en un PC que no actúa de router):
Set-NetIPInterface -InterfaceAlias "<downstream>" -AddressFamily IPv4 -Forwarding Disabled
Set-NetIPInterface -InterfaceAlias "<upstream>"   -AddressFamily IPv4 -Forwarding Disabled
Remove-NetIPAddress -InterfaceAlias "<downstream>" -IPAddress 192.168.138.1 -Confirm:$false -ErrorAction SilentlyContinue
sc.exe start SharedAccess
Get-NetNat   # debe quedar como en la foto inicial
```

Y borrar `%ProgramData%\OpenHotspot\own-network-state.json` si quedó.
Si aun así la red sigue rara: apagar/encender el Wi-Fi, reiniciar el PC
(el AP y la IP del adaptador virtual desaparecen; el objeto NetNat no,
por eso se retira antes) y solo como último recurso el restablecimiento
de red de Windows, sabiendo que borra configuración de adaptadores.

## Limitaciones conocidas

- **Un solo NAT por host**: incompatible con WSL2/Docker/Default Switch
  mientras su NAT exista. Nunca se borra el NAT ajeno.
- **Upstream no fijable**: el tráfico sale por la ruta por defecto del
  PC. Con dos upstreams o una VPN, los clientes salen por donde diga la
  tabla de rutas, no necesariamente por la conexión elegida; el
  preflight lo comprueba y se niega si no coinciden.
- **Solo IPv4**: sin RA/DHCPv6 propios; el DNS puede devolver AAAA sin
  ruta IPv6 (happy eyeballs suele caer a IPv4). IPv6 es fase 4.
- **DoH/DoT se salta el bloqueo**: un cliente con DNS privado cifrado no
  usa nuestro DNS. Bloquear eso de verdad es trabajo del driver/firewall
  de la fase 3.
- **Hyper-V como requisito** (edición Pro + reinicio) y escenario fuera
  del documentado por Microsoft (WinNAT sobre el AP Wi-Fi Direct, no un
  vSwitch): por eso es experimental y con puertas de prueba.
- Mientras dure la sesión, si hubo que parar SharedAccess, no hay
  hotspot móvil de Windows ni red WSL2 nueva.
- Los clientes alcanzan los servicios del host que escuchen en todas las
  interfaces y, vía NAT, la LAN del upstream. Las reglas propias solo
  abren DHCP/DNS desde el hotspot; el resto lo gobierna el firewall de
  Windows como siempre.
- Las reservas y los cambios de ajustes de red propia se aplican en el
  próximo arranque (la lista de bloqueo sí se puede recargar en caliente).
