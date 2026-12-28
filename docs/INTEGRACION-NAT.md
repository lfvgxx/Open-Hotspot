# Integración captura → NAT → inyección (T010/T011)

**Estado**: implementada el 2026-12-28, pendiente de la prueba en la
PC de Leo (escalera A → B de abajo). Driver 0.4 (consumo NAT),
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
- UPnP no entra en este escalón. Punto de extensión: mapeos
  explícitos en `NatEngine` (crear mapeo con bypass del filtrado
  dependiente de dirección y lease) sobre la misma puerta; el rango
  dedicado y el consumo ya dejan el camino listo para la Xbox.
