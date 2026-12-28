# Captura e inyección driver ↔ user-mode — contrato (T007) y escalón 1 (T008 captura)

**Estado**: captura implementada en el driver 0.2 (apagada por
defecto), pendiente de prueba en la PC de Leo. Inyección diseñada
aquí, **no implementada**: es el siguiente escalón, tras validar la
captura en hardware real.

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
   queda nadie copiando paquetes.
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
driver 0.2 y uno nuevo detecta el driver 0.1 porque
`GET_VERSION.Features` vale 0 (sin `OHFILTER_FEATURE_CAPTURE`).

| IOCTL | Función | Entrada | Salida |
|---|---|---|---|
| `OHFILTER_IOCTL_SET_CAPTURE` | `0x803`, write | `OHFILTER_CAPTURE_CONFIG` (24 B) | `OHFILTER_CAPTURE_STATUS` (56 B) |
| `OHFILTER_IOCTL_READ_CAPTURE` | `0x804`, read | `OHFILTER_REQUEST` (8 B) | `OHFILTER_CAPTURE_STATUS` + registros completos |
| *(reservado)* inyección | `0x805`, write | ver «Inyección» | — |

### SET_CAPTURE

`Enabled` debe ser 0 o 1; `Flags`/`Reserved` deben ser 0 (reservados
para filtros futuros por adaptador/MAC). Encender asigna la cola
(128 huecos × 2048 B de trama ≈ 268 KiB de pool no paginado);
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

## Inyección (diseño, siguiente escalón)

Reservada la función `0x805` (`OHFILTER_IOCTL_INJECT`, write,
`METHOD_BUFFERED`). No se define en la cabecera hasta
implementarla, para que ningún cliente la llame por accidente.

- **Entrada**: cabecera fija (`Size`, `Version`, `IfIndex`/
  `NetLuid` destino, dirección: enviar hacia la red o indicar
  hacia arriba, número de registros) + registros con el mismo
  formato de trama que la captura. Límites: trama ≤ 2048 B en este
  escalón (sin jumbo), lote acotado por el mismo máximo de 1 MiB,
  validación completa antes de tocar NDIS.
- **Mecanismo**: pools propios de NBL/NB/MDL del filtro
  (`NdisAllocateNetBufferListPool` y afines), un NBL por trama,
  copia de la trama a buffer propio no paginado. Los envíos
  propios se distinguen en SendComplete por puntero registrado
  (mismo patrón que el OID interno de MAC), nunca por constantes
  en campos reservados. Las indicaciones propias hacia arriba
  respetan `RESOURCES`/retorno igual que el miniport.
- **Pause/Detach**: los envíos/indicaciones propios cuentan como
  pendientes de Pause igual que los de protocolo; Pause no se
  completa con inyecciones en vuelo y Detach espera el rundown.
- **Fail-open**: si el servicio no inyecta, nada cambia. Inyectar
  en un adaptador pausado/desadjuntado devuelve error, no encola
  para después. Sin servicio, no hay NAT y el modo red propia no
  debe activarse (el rollback a ICS sigue siendo el camino seguro,
  FR-007).
- **Escalera**: la inyección entra como su propio escalón probado
  en la PC de Leo (inyectar un ping/ARP de prueba y verlo en
  captura) antes de construir el NAT encima. Nada de NAT + inyección
  sin probar en el mismo paquete.

## Revisión de seguridad (T007)

- Superficie nueva: dos IOCTL tras la ACL SYSTEM/administradores
  existente (FR-008). Un usuario sin privilegios no puede encender
  la captura ni leer tramas ajenas.
- La captura ve todo el tráfico de los adaptadores enlazados,
  incluido el upstream: es una herramienta de administrador, como
  cualquier capturador. Por eso va apagada por defecto, se apaga
  sola sin handles y `ohfilterctl` solo imprime resúmenes (no
  vuelca payloads).
- Sin asignaciones por paquete, sin crecimiento ilimitado, sin
  punteros de user-mode, sin esperas en la ruta de datos: un
  llamante hostil con administrador puede como mucho encender la
  captura y llenar/drenar una cola fija de 268 KiB.
- Riesgo BSOD honesto: el código nuevo corre en la ruta de datos a
  DISPATCH_LEVEL (spinlock, `NdisGetDataBuffer`, copia). Está
  acotado y no retiene NBLs, pero solo la prueba en la PC de Leo
  lo valida; por eso la captura va apagada por defecto — instalar
  el driver 0.2 sin correr `capture` ejercita casi solo el camino
  v0 ya probado, y el primer `capture` es el momento de riesgo
  declarado, con desinstalación documentada.

## Cómo probarlo

Ver `driver/packages/README.md` (paquete full 0.2) y
`src/OpenHotspot.FilterCtl/README.md` (`ohfilterctl capture`).
Éxito del escalón: servicio RUNNING, `version` anuncia captura,
`capture` muestra paquetes TX/RX reales con resúmenes correctos
mientras se genera tráfico, `Dropped` a cero o explicado, red e
ICS intactos durante y después, y desinstalación limpia.
