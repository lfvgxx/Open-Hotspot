# Driver `ohfilter.sys` — fase 3, pass-through + captura (0.2)

Filtro ligero NDIS 6.30 (LWF) propio de Open Hotspot. Se adjunta,
cuenta paquetes/bytes por adaptador y, **solo si user-mode lo activa
por IOCTL**, copia cada paquete a una cola acotada para que el
servicio lo lea (captura, apagada por defecto, fail-open). No hace
NAT todavía, no modifica paquetes, no inyecta tráfico y no descarta
nada en estado Running. La v0 validó la cadena completa (compilar →
firmar de prueba → instalar → adjuntarse a los adaptadores, incluido
el virtual Wi-Fi Direct del AP → leer contadores → desinstalar sin
dejar la red tocada; escalera completa RUNNING el 2026-12-28) y la
captura es el primer escalón hacia el NAT propio en user-mode.
Contrato completo: `docs/CAPTURA-INYECCION.md`.

Clean-room: código e INF originales, escritos desde la documentación
pública de Microsoft sobre drivers de filtro NDIS 6.x. Licencia MIT,
como el resto del proyecto.

## Archivos

| Archivo | Qué es |
|---|---|
| `ohfilter/ohfilter.c` | Driver completo en un solo `.c` (handlers NDIS + dispositivo de control). |
| `ohfilter/ohfilter_ioctl.h` | Contrato IOCTL compartido kernel/servicio, con tamaños fijos y aserciones. |
| `ohfilter/ohfilter.inf` | Instalación NetService: ComponentId `nt_ohfilter`, servicio `OpenHotspotFilter`. |

Identidades sincronizadas (si cambia una, cambian todas):
`NetCfgInstanceId` del INF = `UniqueName` en el código
(`{26E8C39E-08B8-4BC2-8666-480FBEFC28A7}`); servicio
`OpenHotspotFilter` en INF y código; binario `ohfilter.sys`.

## Arquitectura v0

```
protocolos (TCP/IP, ICS en capa IP, ...)
        │  ▲
        ▼  │   Send / Receive / OID / Status: pass-through + conteo
┌───────────────────────────────┐      IOCTL (METHOD_BUFFERED)
│ ohfilter.sys (LWF diagnostic, │◄──── \\.\OpenHotspotFilter
│ monitoring, optional)         │      ACL: solo SYSTEM/admins
│  - contexto por adaptador     │      GET_VERSION
│  - contadores TX/RX 64-bit    │      GET_COUNTERS
│  - sin retener NBLs           │      RESET_COUNTERS
└───────────────────────────────┘
        │  ▲
        ▼  │
miniports: Ethernet, Wi-Fi, adaptador virtual Wi-Fi Direct, USB tethering
```

Decisiones clave:

- **FilterType monitoring (1), FilterClass `diagnostic`,
  FilterRunType optional (2).** Declaramos la verdad (no modificamos
  nada), nos sentamos bajos en la pila para ver el tráfico cerca del
  miniport en ambos lados (AP y upstream) y, si el attach falla en un
  adaptador, ese adaptador arranca sin nosotros. Fail-open: un
  contador nunca debe tumbar la red ni interferir con ICS, cuyo NAT
  vive en la capa IP por encima de los LWF.
- **FilterMediaTypes `ethernet, wlan`.** Cubre Ethernet físico,
  tethering USB y adaptadores virtuales tipo Ethernet (`ethernet`) y
  miniports Wi-Fi nativos más el adaptador virtual Wi-Fi Direct
  (`wlan`). Fuera a propósito: `wan`/`ppip`/`bluetooth` (framing
  distinto, más riesgo sobre el upstream). PPPoE sobre Ethernet sí se
  ve, porque el filtro va en el miniport Ethernet inferior.
- **Sin locks en la ruta de datos.** Contadores con
  `InterlockedAdd64`; el único spinlock protege la lista global de
  adaptadores y solo se toma en attach/detach/IOCTL.
- **Memoria no paginada NX** (`ExAllocatePool2` +
  `POOL_FLAG_NON_PAGED`): handlers de datos a `DISPATCH_LEVEL` y
  compatibilidad HVCI desde el primer día.
- **Dispositivo de control con ACL restrictiva**
  (`IoCreateDeviceSecure`, SDDL solo SYSTEM/administradores,
  `FILE_DEVICE_SECURE_OPEN`). La app sin privilegios nunca habla con
  el driver; solo el servicio elevado, por IPC como hasta ahora.

## Máquina de estados

Por módulo de filtro (uno por adaptador), según el contrato NDIS:

```
Attach ──► Paused ──Restart──► Running ──Pause──► Pausing ──► Paused ──Detach──► (liberado)
                              ▲                                  │
                              └──────────── Restart ─────────────┘
```

- **Attach** (`PASSIVE_LEVEL`): asigna contexto, copia nombre/
  instancia/IfIndex/LUID/media de `AttachParameters`,
  `NdisFSetAttributes`, se publica en la lista global. Si devuelve
  error, NDIS no llama a Detach: se libera todo en el propio Attach.
  No se emite ningún OID aquí.
- **Restart**: estado Running y, si aún no hay MAC, work item que la
  pide con `OID_802_3_CURRENT_ADDRESS` fuera de la llamada NDIS.
- **Pause**: estado Pausing; los handlers de datos que lleguen ya no
  pasan tráfico (completan/devuelven con `NDIS_STATUS_PAUSED`, sin
  contar). Pause solo se completa cuando los NBLs ya pasados a otra
  capa llegan a cero pendientes; si hay pendientes devuelve
  `NDIS_STATUS_PENDING` y `NdisFPauseComplete` se llama desde la
  última compleción. Aunque no retenemos NBLs propios, este drenaje
  es obligatorio: sin él, Detach podría liberar el contexto con
  completaciones aún por llegar.
- **Detach**: solo desde Paused. Retira el adaptador de la lista,
  suelta la referencia del módulo y espera el rundown de referencias
  vivas (IOCTL en vuelo, work item, compleción OID interna) antes de
  liberar el contexto.

La carrera Send/Pause se cierra incrementando primero los pendientes
y leyendo después el estado (y al revés en Pause), con operaciones
interlocked como barreras. La compleción de Pause se hace una sola
vez vía CAS `Pausing → Paused`.

## IOCTLs

Dispositivo `\\.\OpenHotspotFilter`, todo `METHOD_BUFFERED`, tamaños
exactos y versión de protocolo obligatoria en cada petición
(`OHFILTER_REQUEST { Size, Version }`). Detalle y semántica de
contadores en `ohfilter/ohfilter_ioctl.h`.

| IOCTL | Entrada | Salida | Notas |
|---|---|---|---|
| `OHFILTER_IOCTL_GET_VERSION` | `OHFILTER_REQUEST` | `OHFILTER_VERSION_INFO` | Versión driver/protocolo y máximo de adaptadores. |
| `OHFILTER_IOCTL_GET_COUNTERS` | `OHFILTER_REQUEST` | `OHFILTER_COUNTERS` (tamaño fijo, 32 adaptadores) | Foto por adaptador: nombre, instancia, LUID, IfIndex, media, estado, enlace, MAC si se conoce, paquetes/bytes TX/RX. Bandera `TRUNCATED` si hay más de 32. |
| `OHFILTER_IOCTL_RESET_COUNTERS` | `OHFILTER_REQUEST` | — (0 bytes) | Pone a cero todos los contadores. Requiere acceso de escritura. |
| `OHFILTER_IOCTL_SET_CAPTURE` | `OHFILTER_CAPTURE_CONFIG` | `OHFILTER_CAPTURE_STATUS` | Enciende/apaga la captura (apagada por defecto; se apaga sola al cerrarse el último handle). |
| `OHFILTER_IOCTL_READ_CAPTURE` | `OHFILTER_REQUEST` | `OHFILTER_CAPTURE_STATUS` + registros | Drena la cola de captura (128 huecos, descarte contado, trama ≤ 2048 B). |

Semántica de conteo: paquetes = `NET_BUFFER`s que atravesaron el
filtro; bytes = suma de `NET_BUFFER_DATA_LENGTH` (incluye cabecera L2
tal como se presenta al filtro, excluye FCS). TX se cuenta al ofrecer
el tráfico a la capa inferior; RX al indicarlo hacia arriba. Con
LSO, un `NET_BUFFER` puede representar varios segmentos: los bytes
son exactos, los paquetes cuentan `NET_BUFFER`s. La foto de
`GET_COUNTERS` no es transaccional entre adaptadores ni entre
contadores; para estadísticas sobra.

El espejo C# para el servicio: `StructLayout(Sequential, Pack = 8,
CharSet = Unicode)`, arrays fijos con `ByValArray` y los tamaños de
las aserciones de la cabecera (petición 8, versión 24, adaptador 328,
contadores 10520 bytes).

## Qué NO hace todavía

- No NAT, no firewall, no límites por cliente, no DHCP/DNS (siguen en
  user-mode como hasta ahora).
- No modifica, retiene ni inyecta paquetes; no origina tráfico. La
  única copia es la de captura cuando está encendida. El único OID
  que origina es la lectura de MAC.
- No se adjunta a miniports `wan`/`ppip`/`bluetooth`.
- No persiste contadores: se pierden al desadjuntar/reiniciar. El
  historial es trabajo del servicio, muestreando `GET_COUNTERS`.
- No sustituye a ICS todavía: con la v0 instalada, el hotspot sigue
  funcionando igual que en fase 2, solo que ahora podemos contar.

## Compilación e instalación

- C estándar de kernel, sin extensiones MSVC innecesarias: VS + WDK
  (`/kernel`, `/W4`) o clang `-target x86_64-pc-windows-msvc` contra
  cabeceras WDK. Requisitos: WDK ≥ 2004 (`ExAllocatePool2`) y **no**
  definir una versión NDIS superior a 6.30 al compilar (el código
  define `NDIS630` antes de incluir `<ndis.h>`; el tamaño de
  `NDIS_FILTER_DRIVER_CHARACTERISTICS` depende de ello).
- Paquete compilado y firmado de prueba en `ohfilter/package/`
  (`.sys` con firma Authenticode embebida, `.inf`, `.cat` SHA-256
  generado con `tools/make-cat.py` y `.cer` público; hashes y
  estado en docs/FASE3-DRIVER-V0.md). Instalación con test-signing
  y las puertas de la guía; instalar/desinstalar el componente con
  `netcfg.exe -l ohfilter.inf -c s -i nt_ohfilter` / `-u nt_ohfilter`
  (INetCfg; `pnputil` no instala componentes NetService en
  Windows 10). No editar el INF ni el `.sys` del paquete tras
  generar el catálogo.
- Antes de parar el driver, el servicio debe cerrar su handle al
  dispositivo de control.

## Extensión futura: captura/inyección para NAT

La v0 deja los ganchos donde irán las fases siguientes, sin pagar su
complejidad todavía:

1. **Modifying + mandatory.** El NAT exige `FilterType = 2` y
   `FilterRunType = 1` en el INF (ningún cliente debe poder saltarse
   el NAT si el attach falla) y reevaluar `FilterClass`: seguir bajo
   en la pila interesa para ver tramas crudas del AP, pero habrá que
   validar la interacción con otros filtros (antivirus, VPN) en VM.
2. **Clasificación en kernel, lógica en user-mode.** El plan sigue
   siendo kernel mínimo: clasificar por adaptador/MAC de cliente,
   contar, aplicar descartes y límites simples, y desviar el resto
   al servicio por un canal nuevo (IOCTLs de reglas versionados +
   cola de paquetes con NBLs propios asignados desde pools del
   filtro). Nada de lógica NAT compleja en kernel.
3. **Inyección.** Originar NBLs propios exige pools de NBL/NB,
   gestión de compleciones de envíos propios (distinguirlos de los
   de protocolo, igual que hoy se distingue el OID interno por
   puntero registrado) y respetar Pause drenando también los envíos
   propios. El patrón refcount/rundown actual es la base.
4. **Captura sin copia cuando se pueda.** Hoy no tocamos los datos;
   para NAT habrá que leer cabeceras IP/TCP/UDP manejando MDLs
   fragmentados y NBLs con `DataOffset`, nunca asumiendo un buffer
   contiguo. Cualquier copia debe ser acotada y validada.
5. **Endurecimiento continuo.** Driver Verifier (IRQL, pool, DMA si
   aplicara), fuzzing de IOCTLs, VM con snapshot para cada build y
   símbolos guardados por build, como marca el plan (fase 3).
