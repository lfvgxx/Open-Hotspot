# Captura e inyección driver ↔ user-mode — contrato (T007) y escalones 1–2 (T008)

**Estado**: captura (0.2) e inyección (0.3) **validadas en la PC de
Leo el 2026-12-28** (captura: 200 paquetes reales, 0 descartados;
inyección: «Inyección verificada», inyectados 2, fallidos 0; sin
BSOD en ninguna). Consumo NAT implementado en el driver 0.4 para la
integración captura → NAT → inyección, pendiente de prueba con la
escalera de `docs/INTEGRACION-NAT.md`.

**Contexto**: `specs/001-driver-nat-upnp/` (fase B). El diseño sigue
el patrón tipo Connectify ya decidido (ADR-0002): driver LWF pequeño
que captura/inyecta; toda la lógica NAT vive en user-mode. Este
documento es el contrato normativo junto a
`driver/ohfilter/ohfilter_ioctl.h` (kernel) y su espejo C#
`src/OpenHotspot.FilterCtl/Contract.cs`. Si cambian los tres, cambia
este documento en el mismo commit.

## Principios (no negociables)

1. **Fail-open / pass-through intacto.** Sin captura activada, el
   driver es exactamente el v0 estable: cuenta y pasa. Con captura,
   el paquete original **siempre** sigue su camino sin tocar; la
   captura es una copia lateral. Cola llena, copia imposible o
   servicio muerto solo afectan a la copia, nunca al tráfico. ICS
   sigue funcionando igual con la captura encendida o apagada.
2. **Apagada por defecto.** La captura solo se enciende por IOCTL
   explícito de un proceso administrador/SYSTEM (ACL del
   dispositivo). Al cerrarse el último handle del dispositivo, el
   driver la apaga solo y libera la cola: si el servicio se cae, no
   queda nadie copiando paquetes. La inyección tampoco tiene
   ningún camino automático: cada trama inyectada es un IOCTL
   explícito de un administrador/SYSTEM.
3. **Colas acotadas, cero asignaciones en la ruta caliente.** La
   cola se asigna de una vez al encender (PASSIVE_LEVEL, en el
   IOCTL) y se libera al apagar. Send/Receive nunca asignan ni
   liberan memoria; si no hay hueco, descartan la copia y cuentan
   el descarte.
4. **Sin retener NBLs.** La copia es síncrona dentro de
   Send/Receive, antes del pass-through y con los pendientes de
   Pause ya incrementados. El drenaje de Pause y el rundown de
   Detach de la v0 siguen siendo suficientes; la cola guarda
   `IfIndex`/`NetLuid` copiados, nunca punteros al adaptador.
5. **Validación paranoica en kernel.** Tamaños exactos, `Size` y
   `Version` exactos, banderas reservadas a cero, buffers acotados.
   Todo `METHOD_BUFFERED`: el driver nunca toca memoria de
   user-mode.

## IOCTLs

Protocolo v1, aditivo: un `ohfilterctl` viejo funciona contra el
driver 0.3 y uno nuevo detecta capacidades por
`GET_VERSION.Features` (`OHFILTER_FEATURE_CAPTURE` en 0.2+,
`OHFILTER_FEATURE_INJECT` en 0.3+; en 0.1 Features vale 0).

| IOCTL | Función | Entrada | Salida |
|---|---|---|---|
| `OHFILTER_IOCTL_SET_CAPTURE` | `0x803`, write | `OHFILTER_CAPTURE_CONFIG` (24 B) | `OHFILTER_CAPTURE_STATUS` (56 B) |
| `OHFILTER_IOCTL_READ_CAPTURE` | `0x804`, read | `OHFILTER_REQUEST` (8 B) | `OHFILTER_CAPTURE_STATUS` + registros completos |
| `OHFILTER_IOCTL_INJECT` | `0x805`, write | `OHFILTER_INJECT_REQUEST` (40 B) + trama | `OHFILTER_INJECT_STATUS` (48 B) |
| `OHFILTER_IOCTL_SET_CONSUME` | `0x806`, write | `OHFILTER_CONSUME_CONFIG` (72 B) | `OHFILTER_CONSUME_STATUS` (64 B) |

### SET_CAPTURE

`Enabled` debe ser 0 o 1; `Flags`/`Reserved` deben ser 0 (reservados
para filtros futuros por adaptador/MAC). Encender asigna la cola
(512 huecos × 2048 B de trama ≈ 1 MiB de pool no paginado desde el
0.4; eran 128 huecos ≈ 268 KiB);
encender dos veces conserva la cola y su contenido. Apagar libera la
cola y **descarta lo que quedara en ella**: quien captura drena
antes de apagar (`ohfilterctl capture` lo hace). Si la asignación
falla, devuelve `STATUS_INSUFFICIENT_RESOURCES` y la captura sigue
apagada.

### READ_CAPTURE

Drena registros completos en orden de llegada; nunca parte un
registro entre llamadas. El buffer de salida debe caber la cabecera
y el registro más grande posible (56 + 48 + 2048 B) y no pasar de
1 MiB (`OHFILTER_CAPTURE_MAX_READ`); `ohfilterctl` usa 256 KiB. Con
la captura apagada devuelve éxito con `Enabled=0` y cero registros.
No bloquea: si no hay paquetes, devuelve cero y el llamante decide
si espera (poll cada 100 ms en `ohfilterctl`; el servicio NAT
podrá pedir espera bloqueante en un escalón posterior si la
medición lo pide).

### Registro de paquete

`OHFILTER_CAPTURE_RECORD` (48 B) + `CapturedLength` bytes de trama
tal como se presenta al filtro (cabecera L2 incluida, sin FCS),
truncada a 2048 B con bandera `TRUNCATED` si el `NET_BUFFER` era
mayor (jumbo/LSO). Un registro por `NET_BUFFER`. Campos: dirección
(TX = hacia la red en Send, RX = desde la red en Receive),
`IfIndex`/`NetLuid` del adaptador (la identidad completa se cruza
con `GET_COUNTERS`), longitud original, `Sequence` monótona por
carga del driver (detecta huecos por descarte) y
`Timestamp100ns` de `KeQueryInterruptTime` (monótono, no hora de
pared).

### Estadísticas

En la cabecera de estado, acumulativas desde que cargó el driver
(no se resetean al encender/apagar): `Captured` (copiados a la
cola), `Dropped` (no copiados: cola llena o MDL no mapeable a
DISPATCH_LEVEL) y `Truncated`. Un `Dropped` creciente con tráfico
real significa que user-mode no drena bastante rápido o que la cola
es pequeña para esa carga: es la señal para el rediseño de
rendimiento, no un error del tráfico.

## Implementación (driver 0.2)

- `OhfCaptureChain` se llama en Send/Receive solo en estado
  Running, tras contar y antes del pass-through. Apagada: una
  lectura atómica por cadena y retorno. Encendida: spinlock de la
  cola por `NET_BUFFER`, copia con `NdisGetDataBuffer` (maneja
  MDLs encadenados y `DataOffset`; si la trama es contigua devuelve
  puntero a los datos originales y copiamos nosotros, si no copia
  él al hueco). Nunca caminamos MDLs a mano.
- IRQL: Send/Receive pueden llegar a `DISPATCH_LEVEL`; todo lo
  tocado es pool no paginado NX y operaciones seguras a ese IRQL.
- Apagado seguro frente a la ruta de datos: se publica
  `Enabled=0` y cola `NULL` bajo el spinlock y se libera fuera de
  él; un handler que leyó `Enabled=1` y esperaba el lock encuentra
  el estado apagado y no toca memoria liberada.
- Coste conocido: con la captura encendida, un spinlock + copia de
  hasta 2048 B por paquete serializa la ruta de datos entre CPUs.
  Aceptable para validar captura con `ohfilterctl capture`; antes
  del NAT hay que medir con tráfico real y, si hace falta, pasar a
  lotes, colas por adaptador o anillo sin lock. No optimizar a
  ciegas.
- Los defines de bisección `OHF_BISECT_*` y la variante
  `min-oid2` se retiraron en este escalón: la escalera se completó
  el 2026-12-28 con el full RUNNING y el código ya registra todos
  los handlers siempre. El paquete full anterior queda como
  rollback en la PC de Leo (ver `driver/packages/README.md`).

## Inyección (escalón 2, driver 0.3)

`OHFILTER_IOCTL_INJECT` (`0x805`, write, `METHOD_BUFFERED`), una
trama Ethernet completa por llamada. (El diseño T007 permitía
lotes; este escalón hace una trama por llamada a propósito: es lo
mínimo que valida el mecanismo en hardware, y el lote se añadirá
solo si la medición del NAT lo pide.)

- **Entrada**: `OHFILTER_INJECT_REQUEST` (40 B: `Size` = tamaño
  total de la entrada, `Version`, dirección, `IfIndex`/`NetLuid`
  destino, `FrameLength`, reservados a cero) + la trama pegada
  (cabecera L2 incluida, sin FCS), entre 14 y 2048 B (sin jumbo en
  este escalón). Al menos uno de `IfIndex`/`NetLuid` distinto de
  cero; si van los dos, deben casar con el mismo adaptador.
  Validación completa antes de tocar NDIS.
- **Direcciones**: `DOWN` (0) envía hacia la red por el adaptador
  (`NdisFSendNetBufferLists`, puerto 0); `UP` (1) indica hacia la
  pila local (`NdisFIndicateReceiveNetBufferLists`, sin
  `RESOURCES`: los protocolos pueden retener el NBL y lo devuelven
  por el handler de Return).
- **Salida**: `OHFILTER_INJECT_STATUS` (48 B) con el adaptador que
  inyectó y sus totales acumulativos `Injected` (entregadas a
  NDIS) y `Failed` (rechazadas para ese adaptador o envíos hacia
  abajo completados con error por el miniport). No se resetean con
  `RESET_COUNTERS`.
- **Mecanismo**: pool NBL propio por adaptador
  (`NdisAllocateNetBufferListPool`, `fAllocateNetBuffer`, contexto
  de un puntero), creado perezosamente en el primer inject a
  PASSIVE_LEVEL: el camino de instalación/attach no cambia y un
  driver que nunca inyecta no asigna ningún pool. Cada inyección
  copia la trama a buffer propio no paginado con su MDL
  (`NdisAllocateMdl`) y un NBL del pool; nunca se retienen buffers
  de user-mode. Los NBLs propios se distinguen en
  SendComplete/Return por `NdisGetPoolFromNetBufferList`, nunca
  por constantes en campos reservados; las cadenas de compleción
  pueden mezclar propios y ajenos y se separan uno a uno (los
  ajenos siguen el camino v0 exacto, los propios se liberan en el
  handler: NBL + MDL + buffer + contexto).
- **Pause/Detach**: una inyección en vuelo cuenta como pendiente
  de Pause igual que el tráfico ajeno (mismo orden anti-carrera
  incremento→lectura de State); Pause no se completa con
  inyecciones en vuelo y Detach libera el pool tras el rundown,
  sin NBLs vivos. Inyectar en un adaptador no Running devuelve
  `STATUS_INVALID_DEVICE_STATE` y no encola nada para después;
  adaptador inexistente, `STATUS_NOT_FOUND`; sin recursos,
  `STATUS_INSUFFICIENT_RESOURCES`. En los tres casos no se entrega
  nada a NDIS.
- **Contadores y captura**: la trama inyectada cuenta en TX/RX del
  adaptador y, si la captura está encendida, se copia a la cola
  como el tráfico ajeno (así `ohfilterctl inject-test` se verifica
  a sí mismo). Ojo para el NAT: el servicio deberá clasificar por
  dirección/origen para no reinyectar lo que él mismo inyectó.
- **Fail-open**: si el servicio no inyecta, nada cambia. Sin
  servicio no hay NAT y el modo red propia no debe activarse (el
  rollback a ICS sigue siendo el camino seguro, FR-007).
- **Prueba del escalón**: `ohfilterctl inject-test` inyecta un ARP
  broadcast tipo probe (IP origen 0.0.0.0, no envenena cachés;
  `--arp-target` pregunta por una IP concreta) hacia la red y una
  trama ethertype experimental 0x88B5 hacia la pila local, con la
  captura encendida por él mismo para ver ambas. Nada de NAT +
  inyección sin probar en el mismo paquete: el NAT (T009) entra
  tras validar esto en la PC de Leo.

## Revisión de seguridad (T007)

- Superficie nueva: tres IOCTL tras la ACL SYSTEM/administradores
  existente (FR-008). Un usuario sin privilegios no puede encender
  la captura, leer tramas ajenas ni inyectar. Inyectar es una
  capacidad de administrador equivalente a un capturador/inyector
  clásico (p. ej. Npcap con privilegios): por eso va tras la misma
  ACL y sin ningún disparador automático.
- La captura ve todo el tráfico de los adaptadores enlazados,
  incluido el upstream: es una herramienta de administrador, como
  cualquier capturador. Por eso va apagada por defecto, se apaga
  sola sin handles y `ohfilterctl` solo imprime resúmenes (no
  vuelca payloads).
- Sin asignaciones por paquete en captura, sin crecimiento
  ilimitado, sin punteros de user-mode, sin esperas en la ruta de
  datos: un llamante hostil con administrador puede como mucho
  encender la captura y llenar/drenar una cola fija de 268 KiB. La
  inyección asigna por llamada (buffer+MDL+NBL+contexto, todo
  acotado por la trama ≤2048 B) y cada asignación se libera en la
  compleción o en el rechazo; un llamante que inunde de IOCTLs
  solo se inunda a sí mismo, como con cualquier inyector.
- Riesgo BSOD honesto: el código de captura corre en la ruta de
  datos a DISPATCH_LEVEL (spinlock, `NdisGetDataBuffer`, copia) y
  ya se validó en la PC de Leo el 2026-12-28. El de inyección toca
  SendComplete/Return (separación de cadenas) y origina NBLs
  propios: instalar el 0.3 sin correr `inject-test` ejercita casi
  solo el camino 0.2 ya probado (el pool ni se crea), y el primer
  `inject-test` es el momento de riesgo declarado, con
  desinstalación y rollback al 0.2 documentados.

## Cómo probarlo

Ver `driver/packages/README.md` (paquete full vigente) y
`src/OpenHotspot.FilterCtl/README.md` (`ohfilterctl capture` /
`inject-test`). Éxito del escalón de captura (cumplido el
2026-12-28): servicio RUNNING, `version` anuncia captura,
`capture` muestra paquetes TX/RX reales con resúmenes correctos,
`Dropped` a cero o explicado, red e ICS intactos. Éxito del
escalón de inyección: `version` anuncia inyección,
`inject-test` verifica en captura el ARP saliente y la trama
0x88B5 entrante con totales inyectados subiendo y fallidos a cero,
red e ICS intactos durante y después, y desinstalación limpia.


## Consumo NAT (driver 0.4)

`OHFILTER_IOCTL_SET_CONSUME` (`0x806`, write, `METHOD_BUFFERED`),
apagado por defecto y con apagado automático al cerrarse el último
handle. Con la configuración explícita del servicio (adaptadores
downstream/upstream por IfIndex+NetLuid, red interna, gateway, IP
externa y rango de puertos NAT dedicado), en Receive el driver no
indica a la pila local los originales que el NAT va a traducir:
salidas de cliente en el AP y respuestas al rango NAT en el
upstream. Sin esto la pila respondería RST/ICMP unreachable a las
respuestas NAT. Todo lo demás sigue pass-through y la copia de
captura se hace antes e igual. Diseño completo, reglas exactas y
escalera de prueba en `docs/INTEGRACION-NAT.md`; el contrato
normativo sigue siendo `ohfilter_ioctl.h` y sus espejos C#.
