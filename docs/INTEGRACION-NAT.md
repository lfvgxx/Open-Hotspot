# Integración captura → NAT → inyección (T010/T011)

**Estado**: implementada y **validada en la PC de Leo el
2026-12-28** (escalones A y B, ver «Hito validado» al final).
T010/T011 cerradas. UPnP implementado después sobre esta
integración (`docs/UPNP.md`), pendiente de prueba en hardware.
Driver 0.4 (consumo NAT),
servicio con puerta NAT propia, `ohfilterctl nat-dry-run` (escalón A)
y `ohctl nat` / `ohctl rollback-ics`. ICS sigue siendo el modo por
defecto y no se toca; el modo red propia usa este NAT si el driver
0.4+ está instalado, y si no cae a la ruta WinNAT anterior.

## Por qué hacía falta tocar el driver (consumo)

La captura es una copia lateral: el original siempre seguía hacia la
pila local. Para el NAT eso rompe en el upstream: la respuesta del
servidor va dirigida a la IP externa del PC y a un puerto del que
ningún socket es dueño, así que la pila local respondería RST (TCP)
o ICMP port unreachable (UDP) y mataría la conexión que el NAT acaba
de traducir. Es el patrón capturar/pasar/descartar de los LWF de NAT
en user-mode (el análisis de Connectify ya lo anticipaba).

El driver 0.4 añade `OHFILTER_IOCTL_SET_CONSUME` (0x806), apagado
por defecto: con la configuración explícita del servicio, en Receive
no indica a la pila local los originales que el NAT va a traducir:

- En el adaptador del AP: IPv4 con origen en la red interna (no la
  gateway) y destino fuera de la red interna, no multicast/broadcast.
- En el upstream: IPv4 con destino = IP externa y puerto TCP/UDP (o
  identificador ICMP echo reply) dentro del rango NAT dedicado.

Todo lo demás sigue pass-through intacto: ARP, DHCP/DNS hacia la
gateway, cliente a cliente, multicast local (mDNS/SSDP), tráfico
propio del PC e IPv6. La copia de captura se hace antes e igual que
siempre; el servicio traduce desde la copia e inyecta el resultado
hacia la red (DOWN) por el adaptador que toque. Un NBL solo se
consume si todos sus NET_BUFFERs casan. Al cerrarse el último handle
del dispositivo, consumo y captura se apagan solos (fail-open).

La cola de captura crece de 128 a 512 huecos (~1 MiB): con consumo,
un descarte de captura es un paquete perdido, así que la cola debe
absorber ráfagas mientras el servicio drena.

## Rango de puertos dedicado

El NAT de la integración asigna puertos externos solo en
**32768–49151** (sin preservación de puerto), por debajo del rango
efímero de Windows (≥ 49152). Así el driver distingue las respuestas
NAT del tráfico propio del PC sin conocer los mapeos, y el PC sigue
navegando igual mientras el hotspot da internet. Precio honesto: un
programa del PC que escuche en 32768–49151 en el upstream no
recibirá conexiones entrantes mientras la red propia esté activa
(ese tráfico se consume y el NAT lo descarta sin mapeo). El mapeo
sigue siendo endpoint-independent (RFC 4787), que es lo que la Xbox
premia; la preservación de puerto es solo una recomendación (REQ-2).

## Clasificación (router puro)

`src/OpenHotspot.Nat/NatFrameRouter.cs` clasifica cada trama
capturada con las mismas reglas que el consumo del driver, traduce
con `NatEngine` y construye la trama Ethernet a inyectar (MAC del
siguiente salto por ARP en el upstream, MAC del cliente aprendida de
sus tramas/DHCP en el AP, hairpinning de vuelta por el AP). TX se
ignora siempre (tráfico del PC o eco de lo inyectado: sin bucles).
Es lógica pura con tests sintéticos (90 en total con el motor).

Detalles de la integración en el servicio
(`src/OpenHotspot.Core/DriverNatGateway.cs`):

- Arranque: captura ON primero, consumo ON después (ningún original
  consumido sin copia). Parada: consumo OFF primero (pass-through
  inmediato), drenaje, captura OFF, cierre.
- MAC de la puerta upstream resuelta por ARP antes de consumir; si
  no responde, el arranque falla limpio y se revierte todo.
- RSC IPv4 desactivado en downstream/upstream durante la sesión (y
  restaurado al parar, con estado persistente): si el miniport
  coalesce segmentos TCP en NBLs grandes, la captura (2048 B) los
  truncaría y el consumo los perdería.
- MSS TCP recortado a MTU_upstream − 40 si el upstream tiene MTU
  menor que 1500 (p. ej. PPPoE).
- Bucle dedicado: drena la cola (buffer 1 MiB), inyecta un IOCTL por
  trama, expira mapeos y resume estadísticas en el log cada 15 s.
  Si el bucle muere por un error de IOCTL, apaga consumo/captura
  (fail-open), avisa y el motor detiene el hotspot limpio: nunca
  queda la red a medias en silencio.
- Sin forwarding de Windows y sin WinNAT en esta ruta: la pila no
  rutea, el NAT es nuestro. IP gateway y reglas de firewall
  DHCP/DNS se montan como antes, con rollback persistente.

## Escalera de prueba en la PC de Leo

### Escalón A — en seco, sin riesgo (ICS dando internet)

Con el hotspot en modo ICS y el teléfono navegando:

```powershell
ohfilterctl version          # debe anunciar consumo NAT (0.4)
ohfilterctl nat-dry-run --seconds 30
```

Éxito: líneas «habria inyectado InjectUpstream» y el resumen final
con inyectados upstream > 0 y mapeos creados. No inyecta ni consume
nada; si clasifica mal, se ve aquí sin tocar la red. Límite: las
respuestas entrantes las sigue recibiendo ICS, así que la ruta
entrante apenas se ejercita en seco.

### Escalón B — red propia real, un cliente de prueba

Solo si A valida. Primero el teléfono; la Xbox después (UPnP va en
T012–T014, no aquí):

```powershell
ohctl mode own
ohctl start
ohctl status                 # backend DriverNat
ohctl nat                    # mapeos/traducidos/inyectados/consumidos
ohctl leases                 # IP y hostname del teléfono
```

Éxito: el teléfono obtiene IP de nuestro DHCP (192.168.138.x),
resuelve DNS y navega por nuestro NAT; `ohctl nat` muestra mapeos,
traducidos en ambos sentidos, consumidos coherentes con inyectados
y captura perdida a cero (o explicada). Vuelta a ICS en un comando:

```powershell
ohctl rollback-ics
```

## Incidente del primer escalón B (2026-12-28, noche)

Escalón A validado en la PC de Leo: 477 paquetes de cliente
clasificados y «habría inyectado» upstream, 22 mapeos, 0 descartes
NAT y 0 captura perdida en 30 s de navegación real del teléfono.
Ojo: hubo que forzar `--downstream-if 16 --upstream-if 20` porque la
autodetección del dry-run eligió el adaptador virtual equivocado
(if18 en vez del if16 del AP real, habiendo dos adaptadores Wi-Fi
Direct virtuales). **Pendiente de corregir**: la autodetección de
`nat-dry-run` debe elegir el adaptador virtual que tiene la IP
gateway / tráfico de cliente, no el primero que casa por nombre. El
servicio en el escalón B no depende de esa adivinanza (él crea el AP
y conoce su adaptador), así que no bloquea B.

El primer escalón B arrancó bien (AP, DHCP, DNS y NAT propio en
marcha según el log) pero el servicio murió a los ~3 s sin dejar
error en el log propio. El Visor de eventos dio la causa:
`EntryPointNotFoundException: Unable to find an entry point named
'TimeBeginPeriod' in DLL 'winmm.dll'`, en el hilo del bucle NAT
(`DriverNatGateway.Loop`). Las exportaciones reales de winmm.dll
empiezan en minúscula (`timeBeginPeriod`/`timeEndPeriod`); el
P/Invoke las declaraba con mayúscula, compila pero no resuelve en
ejecución, y la excepción escapó del hilo y .NET terminó el proceso.

Corrección (solo C#, sin tocar driver ni INF):

- P/Invoke con `EntryPoint = "timeBeginPeriod"` /
  `"timeEndPeriod"` y `ExactSpelling = true`. Revisados el resto de
  P/Invoke del repo: los demás nombres son correctos (los
  `CharSet.Unicode` resuelven a la variante `W`, `SendARP` y los
  `ExactSpelling` ya casaban con la exportación real).
- El bucle NAT queda envuelto entero en try/catch: ninguna
  excepción de su hilo puede matar el servicio. Todo fallo se
  registra con detalle en el log propio, apaga consumo/captura
  (fail-open) y avisa al motor, que detiene el hotspot limpio
  (`OnDriverNatFatal` → `StopAsync` fuera del hilo del bucle). El
  error queda visible en `ohctl nat` (`LastError`). Si winmm no
  respondiera, el bucle sigue sin resolución de 1 ms en vez de
  morir.
- Recuperación del estado sucio: la sesión muerta dejó SharedAccess
  parado y `own-network-state.json` guardado. Al arrancar el
  servicio, `ReconcileOwnNetworkStateAsync` deshace la sesión
  huérfana (reglas de firewall, IP gateway y restauración de
  SharedAccess); `ohctl start` también reconcilia antes de arrancar
  en cualquier modo. No hace falta rollback manual previo para
  repetir B, aunque `ohctl rollback-ics` sigue disponible.

## Incidente DHCP del escalón B (2026-12-28, ~20:08)

Con la corrección de `timeBeginPeriod` ya en marcha, la red propia
arrancó y se mantuvo (backend DriverNat, DHCP/DNS propios), pero el
teléfono se quedó en «obteniendo IP». Evidencia del log: el teléfono
pedía su IP anterior de ICS (192.168.138.88) y nuestro DHCP respondía
NAK «fuera del pool» (.100–.200); en DISCOVER ofrecía .100 una y otra
vez sin que llegara nunca el REQUEST, ni siquiera tras olvidar la red
en el teléfono. `ohctl nat`: todo a cero, consumidos 0/0 (el driver no
estaba comiéndose nada). La captura de `ohfilterctl` durante la
reconexión salió casi vacía, pero eso tiene explicación propia: el
bucle NAT drena la misma cola de captura que lee `ohfilterctl`, así
que en red propia la captura manual compite con el servicio y no es
diagnóstico fiable. Desde la auditoría del 2026-12-28 el servicio
crea el mutex `Global\OpenHotspot.DriverNatActive` mientras su NAT
corre y `ohfilterctl capture|nat-dry-run|inject-test` se niega a
drenar la cola en ese estado (salvo `--force` explícito); si aun así
la captura aparece apagada con el consumo encendido, el bucle la
reenciende y registra el hueco de secuencia.

Causa encontrada en el código (dos fallos que se sumaban):

1. **El OFFER broadcast salía por la interfaz equivocada.** El
   servidor DHCP enviaba con un `SendTo` pelado a 255.255.255.255
   desde un socket atado a 0.0.0.0, sin fijar interfaz de salida. En
   un PC multihomed Windows elige la salida del broadcast limitado
   por métrica/ruta por defecto: el upstream (tethering, con puerta
   de enlace), no el adaptador virtual del AP. El OFFER nunca llegaba
   al teléfono, que reintentaba DISCOVER sin mandar REQUEST. El
   formato del paquete era correcto (opciones 53/54/51/1/3/6, cookie,
   chaddr, flag broadcast ecoado, 300 bytes) y las reglas de firewall
   `OpenHotspot-*` solo filtran entrada; el DISCOVER sí llegaba.
2. **NAK a la IP pedida fuera del pool.** ICS reparte en toda la /24;
   al cambiar a red propia el cliente pide su IP de ICS (.88) y el
   NAK «fuera del pool» lo metía en bucle.

Corrección (solo C#, sin tocar driver ni INF):

- Envío fijado a la interfaz downstream con `WSASendMsg` +
  `IP_PKTINFO` (`ipi_ifindex` = downstream, `ipi_addr` = IP del
  servidor) cuando hay `InterfaceIndex` y estamos en Windows (.NET no
  expone SendMessage con datos de control; las estructuras se
  construyen a mano, layout x64). Si ese envío fallara, aviso en el
  log (máx. uno por minuto, con el código WSA) y reintento como
  broadcast de subred (192.168.138.255), que Windows enruta por la
  interfaz dueña de la subred.
- IP pedida (opción 50 / ciaddr) libre dentro de la subred se acepta
  aunque caiga fuera del pool, en DISCOVER (se ofrece) y en REQUEST
  (ACK). Se mantiene NAK para otra subred, red/broadcast, IP del
  servidor/gateway, cuarentena, reserva o concesión de otro. Si la
  usa un equipo con IP estática, el DECLINE la pone en cuarentena
  como ya pasaba con el pool.
- Log DHCP enriquecido: OFFER/ACK/NAK registran destino del envío,
  flag broadcast del cliente y si la salida va fijada a interfaz.
- Tests nuevos en `tests/OpenHotspot.Dhcp.Tests` (16, enlazan las
  fuentes DHCP reales en net10.0 pelado): regresión .88, destino
  broadcast sin IP/con flag, ACK unicast en renovación, NAK de otra
  subred/gateway/IP de otro, DORA completo. NAT/router sigue 90/90 y
  la solución compila 0 errores/0 warnings. El envío fijado en sí
  solo se puede validar en hardware Windows: es lo que prueba la
  repetición del escalón B. T010/T011 siguen abiertas hasta que el
  teléfono navegue en red propia.

## Riesgos honestos

- El escalón B es el primer momento en que tráfico real depende de
  nuestro NAT. Fallos posibles y cómo se notan: clasificación mal
  (cliente sin internet, contadores incoherentes en `ohctl nat`),
  cola de captura llena bajo ráfagas (captura perdida > 0, TCP
  reintenta y va lento), RSC no desactivable (descartes por trama
  truncada), upstream que cambia de IP a mitad de sesión (mapeos
  muertos; reiniciar el hotspot), fragmentos IP e ICMP no-echo
  descartados contados (documentado en `docs/NAT.md`).
- Rendimiento de este escalón: un IOCTL por trama inyectada y
  drenaje por polling a 1 ms. Suficiente para navegar/jugar por un
  upstream doméstico; si los contadores piden lotes, se harán con
  medición, no a ciegas.
- BSOD: el código nuevo del driver corre en Receive (parseo de
  cabeceras y separación de cadenas). Instalar el 0.4 sin activar
  red propia ejercita casi solo el camino 0.3 ya validado; el primer
  consumo real es el escalón B, con rollback al paquete 0.3 guardado
  y vuelta a ICS en un comando.
- UPnP no entraba en este escalón; se implementó después sobre los
  mapeos explícitos de `NatEngine` (bypass del filtrado dependiente
  de dirección y lease), con el rango de consumo ensanchado en
  caliente para puertos bajos como el 3074 de Xbox. Ver
  `docs/UPNP.md`.

## Hito validado (2026-12-28, noche, PC de Leo)

Con las correcciones de `timeBeginPeriod` y del OFFER DHCP ya en
marcha, el escalón B validó en hardware real (MiniOS, upstream
tethering USB 192.168.224.201, downstream Wi-Fi Direct):

- Teléfono con concesión de nuestro DHCP (192.168.138.100): 51
  mapeos, 965 paquetes traducidos de salida y 1023 de entrada,
  inyectados sin fallos, captura perdida 0, DNS propio con 46
  consultas. Minutos después: 126 mapeos creados, 2096/2429
  traducidos, captura perdida 0.
- Xbox One conectada (192.168.138.101): **NAT abierta tres veces
  seguidas, sin UPnP todavía**, por el mapeo endpoint-independent.
  255 mapeos creados, 4549 sal / 4847 ent, captura perdida 0.
  Descartes: NAT 20, vecino desconocido 2, malformados 133
  (fragmentos/ICMP no-echo contados, como estaba documentado).
- T010/T011 cerradas con esta evidencia. UPnP (T012–T014) se
  implementó a continuación a petición de Leo; su prueba busca ver
  los mapeos de la consola, no un cambio de tipo de NAT garantizado.

Nota de la sesión: Leo creyó ver que el teléfono se desconectó solo
en algún momento. El log de 20:33–20:37 no muestra ninguna línea del
teléfono (ni desasociación, ni renovación DHCP —el lease es de 24 h,
T1 a las 12 h—, ni error), su concesión seguía vigente y las
estadísticas NAT crecían con normalidad (tráfico de la Xbox); solo
hubo dos avisos de upstream DNS sin respuesta en 2 s. Sin evidencia
de fallo nuestro: encaja mejor con el teléfono marcando la red sin
internet un momento (validación Android ante un DNS lento) o
suspensión Wi-Fi, agravado porque el propio teléfono era la fuente
del tethering upstream. Para la próxima vez, el log registra cuando
un cliente deja de verse en ARP y cuando reaparece, con el hueco
(`ClientTracker`); DHCP ya registraba concesión/renovación/RELEASE/
DECLINE y el AP su aborto.
