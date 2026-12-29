/*
 * ohfilter_ioctl.h - Contrato IOCTL entre ohfilter.sys y el servicio
 * Open Hotspot (user-mode).
 *
 * Licencia: MIT. Copyright (c) 2026 Proyecto Open Hotspot.
 *
 * Clean-room: este contrato es diseño propio del proyecto, escrito a
 * partir de la documentación pública de Microsoft sobre IOCTLs
 * (METHOD_BUFFERED, CTL_CODE) y drivers de filtro NDIS 6.x. No contiene
 * código, constantes ni estructuras de ningún producto de terceros.
 *
 * Reglas del contrato (pensadas para que el lado kernel pueda validar
 * de forma paranoica y para que C# P/Invoke pueda espejarlo sin
 * sorpresas):
 *
 *  - Las estructuras de control tienen tamaño fijo, sin punteros.
 *    Las únicas partes variables son la respuesta de READ_CAPTURE
 *    (cabecera fija + registros completos, acotada a
 *    OHFILTER_CAPTURE_MAX_READ) y la trama que sigue a la cabecera
 *    fija de INJECT (una trama por llamada, acotada a
 *    OHFILTER_INJECT_MAX_FRAME).
 *    Los tamaños se comprueban con aserciones al final de la cabecera.
 *  - Toda petición lleva Size (tamaño exacto de la estructura de
 *    entrada) y Version (versión del protocolo). El driver rechaza
 *    cualquier tamaño distinto del exacto y cualquier versión que no
 *    sea OHFILTER_PROTOCOL_VERSION.
 *  - Todos los IOCTL usan METHOD_BUFFERED: el I/O manager copia los
 *    buffers, así que el driver nunca toca memoria de user-mode
 *    directamente.
 *  - Los contadores son de 64 bits y monótonos (salvo RESET_COUNTERS).
 *    "Paquetes" = número de NET_BUFFER que atravesaron el filtro;
 *    "bytes" = suma de NET_BUFFER_DATA_LENGTH, es decir, incluye la
 *    cabecera L2 tal como se presenta al filtro y excluye el FCS.
 *    Con LSO/LSOv2 un NET_BUFFER puede representar varios segmentos
 *    TCP: los bytes siguen siendo exactos, el conteo de paquetes
 *    cuenta NET_BUFFERs, no segmentos en el cable.
 *
 * Requisitos de inclusión:
 *  - Kernel: incluir después de <ndis.h> (o <ntddk.h>).
 *  - User-mode C/C++: incluir después de <windows.h> y <winioctl.h>.
 *  - C#: espejar las estructuras con [StructLayout(LayoutKind.Sequential,
 *    Pack = 8, CharSet = CharSet.Unicode)] y arrays fijos
 *    [MarshalAs(UnmanagedType.ByValArray, SizeConst = ...)].
 */

#ifndef OHFILTER_IOCTL_H
#define OHFILTER_IOCTL_H

#ifdef __cplusplus
extern "C" {
#endif

/* ------------------------------------------------------------------ */
/* Versiones                                                           */
/* ------------------------------------------------------------------ */

/* Versión del protocolo IOCTL. Sube solo con cambios incompatibles. */
#define OHFILTER_PROTOCOL_VERSION   1u

/* Versión del driver (informativa, devuelta por GET_VERSION).
 * 0.2 = v0 pass-through + captura opcional (apagada por defecto).
 * 0.3 = 0.2 + inyección de una trama por IOCTL (solo a petición
 * explícita de un administrador/SYSTEM; nada se inyecta solo).
 * 0.4 = 0.3 + consumo NAT opcional (apagado por defecto): con una
 * configuración explícita del servicio, el driver deja de indicar
 * hacia la pila local los originales que el NAT va a traducir
 * (salidas de cliente en el AP y respuestas al rango NAT en el
 * upstream), para que la pila no responda RST/ICMP unreachable a
 * paquetes que no son suyos. La copia de captura se hace igual.
 * Sin configuración, o al cerrarse el último handle, pass-through
 * exacto como en 0.3 (fail-open).
 * 0.5 = 0.4 + correcciones de la auditoría externa 2026-12-28
 * (Fase 1, solo driver): pool NBL de inyección con ContextSize
 * reservado de verdad (C-01), READ_CAPTURE troceado para no copiar
 * hasta 1 MiB con el spinlock global tomado (M-13), validación del
 * rango de puertos de SET_CONSUME sin desbordamiento (M-14),
 * referencias a los adaptadores retenidas hasta publicar la
 * configuración de consumo (B-05) y cancelación del OID interno de
 * MAC al vencer el timeout y en Detach (B-06). Sin cambios de
 * protocolo ni de capacidades: mismo contrato v1 que 0.4. */
#define OHFILTER_DRIVER_MAJOR       0u
#define OHFILTER_DRIVER_MINOR       5u

/* Capacidades (OHFILTER_VERSION_INFO.Features). Aditivas dentro del
 * protocolo v1: un cliente viejo ignora el campo y un driver viejo
 * responde STATUS_INVALID_DEVICE_REQUEST a los IOCTL nuevos. */
#define OHFILTER_FEATURE_CAPTURE    0x00000001u
#define OHFILTER_FEATURE_INJECT     0x00000002u
#define OHFILTER_FEATURE_CONSUME    0x00000004u

/* Máximo de adaptadores devueltos en una sola llamada GET_COUNTERS.
 * Si hay más módulos adjuntos, AdapterCount vale este máximo,
 * TotalAdapters indica el total real y se activa la bandera
 * OHFILTER_COUNTERS_FLAG_TRUNCATED. 32 es holgado para un PC: cada
 * adaptador físico/virtual consume un módulo de filtro. */
#define OHFILTER_MAX_ADAPTERS       32u

/* Longitudes fijas de nombre (en WCHAR, incluyendo el NUL final).
 * BaseMiniportName tiene la forma \DEVICE\{GUID} (48 caracteres);
 * 64 deja margen. InstanceName es el nombre visible ("Ethernet",
 * "Wi-Fi", el adaptador virtual Wi-Fi Direct, etc.). */
#define OHFILTER_NAME_CHARS         64u
#define OHFILTER_INSTANCE_CHARS     64u

/* ------------------------------------------------------------------ */
/* Códigos IOCTL                                                       */
/* ------------------------------------------------------------------ */

/* FILE_DEVICE_NETWORK y CTL_CODE vienen de <winioctl.h> en user-mode
 * y de <ntddk.h>/<ndis.h> en kernel. Las definiciones de reserva solo
 * existen para que la cabecera se pueda leer/compilar de forma aislada
 * (p. ej. para comprobar tamaños); los valores son los públicos de
 * Microsoft. */
#ifndef FILE_DEVICE_NETWORK
#define FILE_DEVICE_NETWORK         0x00000012u
#endif

#ifndef METHOD_BUFFERED
#define METHOD_BUFFERED             0u
#endif

#ifndef FILE_READ_ACCESS
#define FILE_READ_ACCESS            0x0001u
#endif

#ifndef FILE_WRITE_ACCESS
#define FILE_WRITE_ACCESS           0x0002u
#endif

#ifndef CTL_CODE
#define CTL_CODE(DeviceType, Function, Method, Access) \
    (((DeviceType) << 16) | ((Access) << 14) | ((Function) << 2) | (Method))
#endif

/* Funciones 0x800..0xFFF: rango reservado a fabricantes según la
 * documentación pública de CTL_CODE. */
#define OHFILTER_IOCTL_GET_VERSION  \
    CTL_CODE(FILE_DEVICE_NETWORK, 0x800, METHOD_BUFFERED, FILE_READ_ACCESS)
#define OHFILTER_IOCTL_GET_COUNTERS \
    CTL_CODE(FILE_DEVICE_NETWORK, 0x801, METHOD_BUFFERED, FILE_READ_ACCESS)
#define OHFILTER_IOCTL_RESET_COUNTERS \
    CTL_CODE(FILE_DEVICE_NETWORK, 0x802, METHOD_BUFFERED, FILE_WRITE_ACCESS)
/* Captura (fase B, escalón 1): activar/desactivar y leer la cola. */
#define OHFILTER_IOCTL_SET_CAPTURE \
    CTL_CODE(FILE_DEVICE_NETWORK, 0x803, METHOD_BUFFERED, FILE_WRITE_ACCESS)
#define OHFILTER_IOCTL_READ_CAPTURE \
    CTL_CODE(FILE_DEVICE_NETWORK, 0x804, METHOD_BUFFERED, FILE_READ_ACCESS)
/* Inyección (fase B, escalón 2): una trama Ethernet completa por
 * llamada, hacia la red (abajo) o hacia la pila local (arriba). */
#define OHFILTER_IOCTL_INJECT \
    CTL_CODE(FILE_DEVICE_NETWORK, 0x805, METHOD_BUFFERED, FILE_WRITE_ACCESS)
/* Consumo NAT (integración T010/T011): configuración explícita de
 * qué originales no se indican a la pila local. Apagado por defecto
 * y con apagado automático al cerrarse el último handle. */
#define OHFILTER_IOCTL_SET_CONSUME \
    CTL_CODE(FILE_DEVICE_NETWORK, 0x806, METHOD_BUFFERED, FILE_WRITE_ACCESS)

/* ------------------------------------------------------------------ */
/* Estados de un módulo de filtro (reflejan la máquina de estados     */
/* NDIS: attach -> restart/running <-> pause/paused -> detach).       */
/* ------------------------------------------------------------------ */

#define OHFILTER_STATE_UNKNOWN      0u
#define OHFILTER_STATE_RUNNING      1u
#define OHFILTER_STATE_PAUSING      2u
#define OHFILTER_STATE_PAUSED       3u
#define OHFILTER_STATE_DETACHING    4u

/* Estado de enlace, actualizado con indicaciones de estado NDIS
 * (NDIS_STATUS_MEDIA_CONNECT / DISCONNECT) y el valor inicial de
 * AttachParameters. */
#define OHFILTER_LINK_UNKNOWN       0u
#define OHFILTER_LINK_CONNECTED     1u
#define OHFILTER_LINK_DISCONNECTED  2u

/* Banderas de OHFILTER_COUNTERS.Flags */
#define OHFILTER_COUNTERS_FLAG_TRUNCATED 0x00000001u

/* ------------------------------------------------------------------ */
/* Estructuras                                                         */
/*                                                                     */
/* Alineación natural con Pack=8: los UINT64 van primero tras los     */
/* nombres para que no aparezca relleno implícito salvo el final,     */
/* que está documentado y comprobado por aserción.                    */
/* ------------------------------------------------------------------ */

/* Entrada común a los tres IOCTL. Size debe ser exactamente
 * sizeof(OHFILTER_REQUEST) y Version OHFILTER_PROTOCOL_VERSION. */
typedef struct _OHFILTER_REQUEST {
    UINT32 Size;
    UINT32 Version;
} OHFILTER_REQUEST;

/* Salida de OHFILTER_IOCTL_GET_VERSION. */
typedef struct _OHFILTER_VERSION_INFO {
    UINT32 Size;            /* sizeof(OHFILTER_VERSION_INFO) */
    UINT32 Version;         /* OHFILTER_PROTOCOL_VERSION */
    UINT32 DriverMajor;     /* OHFILTER_DRIVER_MAJOR */
    UINT32 DriverMinor;     /* OHFILTER_DRIVER_MINOR */
    UINT32 MaxAdapters;     /* OHFILTER_MAX_ADAPTERS */
    UINT32 Features;        /* OHFILTER_FEATURE_* (0 en driver 0.1) */
} OHFILTER_VERSION_INFO;

/* Contadores e identidad de un adaptador (un módulo de filtro). */
typedef struct _OHFILTER_ADAPTER_COUNTERS {
    WCHAR  Name[OHFILTER_NAME_CHARS];           /* \DEVICE\{GUID} */
    WCHAR  InstanceName[OHFILTER_INSTANCE_CHARS]; /* nombre visible */
    UINT64 NetLuid;         /* NET_LUID.Value del miniport base */
    UINT64 TxPackets;       /* NET_BUFFERs enviados hacia abajo */
    UINT64 TxBytes;         /* suma de DataLength en TX */
    UINT64 RxPackets;       /* NET_BUFFERs indicados hacia arriba */
    UINT64 RxBytes;         /* suma de DataLength en RX */
    UINT32 IfIndex;         /* NET_IFINDEX del miniport base */
    UINT32 State;           /* OHFILTER_STATE_* */
    UINT32 MediaType;       /* NDIS_MEDIUM del miniport base */
    UINT32 PhysicalMediaType; /* NDIS_PHYSICAL_MEDIUM */
    UINT32 LinkState;       /* OHFILTER_LINK_* */
    UINT32 Reserved0;       /* debe ser 0 */
    UCHAR  MacAddress[6];   /* válida solo si MacValid != 0 */
    UCHAR  MacValid;        /* 1 si OID_802_3_CURRENT_ADDRESS ok */
    UCHAR  Reserved1;       /* debe ser 0 */
    /* Relleno final de 4 bytes hasta múltiplo de 8 (implícito). */
} OHFILTER_ADAPTER_COUNTERS;

/* Salida de OHFILTER_IOCTL_GET_COUNTERS. Tamaño fijo siempre: el
 * llamante reserva sizeof(OHFILTER_COUNTERS) (~10,5 KiB) y el driver
 * exige exactamente ese tamaño de salida. */
typedef struct _OHFILTER_COUNTERS {
    UINT32 Size;            /* sizeof(OHFILTER_COUNTERS) */
    UINT32 Version;         /* OHFILTER_PROTOCOL_VERSION */
    UINT32 AdapterCount;    /* entradas válidas en Adapters[] */
    UINT32 TotalAdapters;   /* módulos adjuntos en total */
    UINT32 Flags;           /* OHFILTER_COUNTERS_FLAG_* */
    UINT32 Reserved;        /* debe ser 0 */
    OHFILTER_ADAPTER_COUNTERS Adapters[OHFILTER_MAX_ADAPTERS];
} OHFILTER_COUNTERS;


/* ------------------------------------------------------------------ */
/* Captura de paquetes (driver -> user-mode)                           */
/*                                                                     */
/* Diseño completo y contrato de la futura inyección en               */
/* docs/CAPTURA-INYECCION.md. Resumen normativo:                       */
/*  - Apagada por defecto. SET_CAPTURE la activa; al cerrarse el      */
/*    último handle del dispositivo el driver la apaga solo           */
/*    (fail-open: si el servicio muere, el tráfico sigue pass-        */
/*    through sin copiar nada).                                       */
/*  - Cola global acotada de OHFILTER_CAPTURE_CAPACITY registros.     */
/*    Si se llena, el paquete nuevo NO se copia y Dropped sube; el    */
/*    paquete original siempre sigue su camino sin tocar.            */
/*  - Un registro por NET_BUFFER, con la trama tal como se presenta   */
/*    al filtro (cabecera L2 incluida, sin FCS), truncada a           */
/*    OHFILTER_CAPTURE_MAX_FRAME bytes (bandera TRUNCATED).            */
/*  - READ_CAPTURE drena registros completos en orden de llegada;     */
/*    nunca parte un registro entre dos llamadas.                     */
/* ------------------------------------------------------------------ */

/* 512 huecos (0.4; eran 128): con el NAT consumiendo originales, un
 * descarte de captura es un paquete perdido, así que la cola absorbe
 * ráfagas mayores mientras user-mode drena. ~1 MiB de pool no
 * paginado asignado solo al encender la captura. */
#define OHFILTER_CAPTURE_CAPACITY   512u
#define OHFILTER_CAPTURE_MAX_FRAME  2048u
/* Buffer de salida máximo aceptado por READ_CAPTURE (1 MiB). El
 * llamante típico usa 256 KiB; el límite evita que un llamante pida
 * al I/O manager un SystemBuffer desproporcionado. */
#define OHFILTER_CAPTURE_MAX_READ   (1024u * 1024u)

#define OHFILTER_CAPTURE_DIR_TX     0u  /* hacia la red (Send) */
#define OHFILTER_CAPTURE_DIR_RX     1u  /* desde la red (Receive) */

#define OHFILTER_CAPTURE_FLAG_TRUNCATED 0x00000001u

/* Entrada de OHFILTER_IOCTL_SET_CAPTURE. Enabled debe ser 0 o 1;
 * Flags y Reserved deben ser 0 (reservados para filtros futuros). */
typedef struct _OHFILTER_CAPTURE_CONFIG {
    UINT32 Size;            /* sizeof(OHFILTER_CAPTURE_CONFIG) */
    UINT32 Version;         /* OHFILTER_PROTOCOL_VERSION */
    UINT32 Enabled;         /* 0 = apagar, 1 = encender */
    UINT32 Flags;           /* debe ser 0 */
    UINT32 Reserved;        /* debe ser 0 */
    UINT32 Reserved1;       /* debe ser 0 */
} OHFILTER_CAPTURE_CONFIG;

/* Salida de SET_CAPTURE y cabecera de READ_CAPTURE. En READ_CAPTURE
 * le siguen PacketCount registros OHFILTER_CAPTURE_RECORD pegados,
 * cada uno de RecordSize bytes (cabecera + CapturedLength, sin
 * relleno entre registros); BytesUsed es el total válido devuelto
 * incluyendo esta cabecera. En SET_CAPTURE PacketCount y BytesUsed
 * valen 0 y Queued refleja la cola tras aplicar el cambio.
 * Captured/Dropped/Truncated son acumulativos desde que se cargó el
 * driver (no se resetean al encender/apagar). */
typedef struct _OHFILTER_CAPTURE_STATUS {
    UINT32 Size;            /* sizeof(OHFILTER_CAPTURE_STATUS) */
    UINT32 Version;         /* OHFILTER_PROTOCOL_VERSION */
    UINT32 Enabled;         /* 1 si la captura está encendida */
    UINT32 Queued;          /* registros esperando en la cola */
    UINT32 Capacity;        /* OHFILTER_CAPTURE_CAPACITY */
    UINT32 PacketCount;     /* registros en esta respuesta */
    UINT32 BytesUsed;       /* bytes válidos en esta respuesta */
    UINT32 Reserved;        /* debe ser 0 */
    UINT64 Captured;        /* registros copiados a la cola */
    UINT64 Dropped;         /* no copiados: cola llena o copia imposible */
    UINT64 Truncated;       /* copiados truncados a MAX_FRAME */
} OHFILTER_CAPTURE_STATUS;

/* Cabecera de un paquete capturado; le siguen CapturedLength bytes
 * de trama. RecordSize = sizeof(OHFILTER_CAPTURE_RECORD) +
 * CapturedLength. Sequence es monótona por carga del driver y sirve
 * para detectar huecos (descartes). Timestamp100ns es
 * KeQueryInterruptTime (monótono, no hora de pared). IfIndex y
 * NetLuid identifican el adaptador; la identidad completa (nombre,
 * MAC) se cruza con GET_COUNTERS. */
typedef struct _OHFILTER_CAPTURE_RECORD {
    UINT32 RecordSize;
    UINT32 Direction;       /* OHFILTER_CAPTURE_DIR_* */
    UINT32 IfIndex;
    UINT32 OriginalLength;  /* NET_BUFFER_DATA_LENGTH completo */
    UINT32 CapturedLength;  /* bytes de trama que siguen */
    UINT32 Flags;           /* OHFILTER_CAPTURE_FLAG_* */
    UINT64 Sequence;
    UINT64 Timestamp100ns;
    UINT64 NetLuid;
    /* UCHAR Data[CapturedLength]; */
} OHFILTER_CAPTURE_RECORD;

/* ------------------------------------------------------------------ */
/* Inyección de paquetes (user-mode -> driver)                         */
/*                                                                     */
/* Diseño completo en docs/CAPTURA-INYECCION.md. Resumen normativo:   */
/*  - Una trama Ethernet completa por llamada (cabecera L2 incluida,  */
/*    sin FCS), entre OHFILTER_INJECT_MIN_FRAME y                     */
/*    OHFILTER_INJECT_MAX_FRAME bytes. Sin jumbo en este escalón.     */
/*  - Dirección DOWN: el driver la envía hacia la red por el          */
/*    adaptador indicado (como si la hubiera originado un protocolo   */
/*    local). Dirección UP: la indica hacia la pila local (como si    */
/*    acabara de llegar de la red).                                   */
/*  - El adaptador se identifica por IfIndex y/o NetLuid (al menos    */
/*    uno distinto de cero; si van los dos, deben casar con el mismo  */
/*    adaptador). Debe existir y estar Running: si está pausado o     */
/*    desadjuntado, la llamada falla y no se encola nada para luego.  */
/*  - Nada se inyecta sin este IOCTL explícito (ACL SYSTEM/           */
/*    administradores del dispositivo). El driver copia la trama a    */
/*    memoria propia; nunca retiene buffers de user-mode.             */
/*  - Las tramas inyectadas cuentan en los contadores TX/RX del       */
/*    adaptador y, si la captura está encendida, se copian a la cola  */
/*    como el tráfico ajeno (así inject-test se verifica a sí mismo). */
/* ------------------------------------------------------------------ */

#define OHFILTER_INJECT_MIN_FRAME   14u   /* cabecera Ethernet */
#define OHFILTER_INJECT_MAX_FRAME   2048u /* sin jumbo en este escalón */

#define OHFILTER_INJECT_DIR_DOWN    0u  /* hacia la red (TX) */
#define OHFILTER_INJECT_DIR_UP      1u  /* hacia la pila local (RX) */

/* Entrada de OHFILTER_IOCTL_INJECT: cabecera fija + FrameLength
 * bytes de trama pegados. Size es el tamaño TOTAL de la entrada
 * (sizeof(OHFILTER_INJECT_REQUEST) + FrameLength) y debe coincidir
 * exactamente con el tamaño de buffer que declara el I/O manager.
 * Flags y Reserved deben ser 0. */
typedef struct _OHFILTER_INJECT_REQUEST {
    UINT32 Size;            /* total: cabecera + trama */
    UINT32 Version;         /* OHFILTER_PROTOCOL_VERSION */
    UINT32 Direction;       /* OHFILTER_INJECT_DIR_* */
    UINT32 IfIndex;         /* adaptador destino (0 = usar NetLuid) */
    UINT64 NetLuid;         /* adaptador destino (0 = usar IfIndex) */
    UINT32 FrameLength;     /* bytes de trama que siguen */
    UINT32 Flags;           /* debe ser 0 */
    UINT32 Reserved;        /* debe ser 0 */
    UINT32 Reserved1;       /* debe ser 0 */
    /* UCHAR Frame[FrameLength]; */
} OHFILTER_INJECT_REQUEST;

/* Salida de OHFILTER_IOCTL_INJECT. Injected/Failed son los totales
 * acumulativos del adaptador destino desde que se adjuntó (no se
 * resetean con RESET_COUNTERS, que solo toca TX/RX): Injected cuenta
 * tramas entregadas a NDIS; Failed, peticiones rechazadas para ese
 * adaptador (pausado, sin recursos) y envíos hacia abajo que el
 * miniport completó con error. */
typedef struct _OHFILTER_INJECT_STATUS {
    UINT32 Size;            /* sizeof(OHFILTER_INJECT_STATUS) */
    UINT32 Version;         /* OHFILTER_PROTOCOL_VERSION */
    UINT32 Direction;       /* eco de la petición */
    UINT32 IfIndex;         /* adaptador que inyectó */
    UINT64 NetLuid;         /* adaptador que inyectó */
    UINT64 Injected;        /* total entregadas a NDIS */
    UINT64 Failed;          /* total rechazadas/completadas con error */
    UINT32 Reserved;        /* debe ser 0 */
    UINT32 Reserved1;       /* debe ser 0 */
} OHFILTER_INJECT_STATUS;


/* ------------------------------------------------------------------ */
/* Consumo NAT (driver 0.4, integración captura -> NAT -> inyección)  */
/*                                                                    */
/* Diseño completo en docs/INTEGRACION-NAT.md. Resumen normativo:     */
/*  - Apagado por defecto. SET_CONSUME con Enabled=1 y una            */
/*    configuración completa lo enciende; Enabled=0 lo apaga. Al      */
/*    cerrarse el último handle del dispositivo se apaga solo         */
/*    (fail-open: si el servicio muere, pass-through exacto).         */
/*  - Encendido, en Receive el driver NO indica hacia la pila local    */
/*    (devuelve los NBLs al miniport, o no los indica si venían con   */
/*    RESOURCES) los paquetes que el NAT de user-mode va a traducir:  */
/*      a) En el adaptador downstream (AP): IPv4 con origen en la     */
/*         red interna (y no la gateway) y destino fuera de la red   */
/*         interna, no multicast ni broadcast.                       */
/*      b) En el adaptador upstream: IPv4 con destino = IP externa    */
/*         y puerto TCP/UDP (o identificador ICMP echo reply) dentro */
/*         de [PortRangeStart, PortRangeEnd], el rango NAT dedicado. */
/*    Todo lo demás sigue pass-through intacto: ARP, DHCP/DNS hacia   */
/*    la gateway, cliente a cliente, multicast local, tráfico        */
/*    propio del PC (puertos efímeros >= 49152, fuera del rango) e    */
/*    IPv6. La copia de captura se hace antes e igual que siempre:    */
/*    el servicio traduce desde la copia e inyecta el resultado.      */
/*  - Sin esto, la pila local respondería RST (TCP) o ICMP port       */
/*    unreachable (UDP) a las respuestas NAT dirigidas a la IP        */
/*    externa, porque no hay socket dueño de esos puertos: el NAT     */
/*    no funcionaría. Es el mismo patrón capturar/pasar/descartar     */
/*    de los LWF de NAT en user-mode.                                 */
/*  - Un NBL solo se consume si TODOS sus NET_BUFFERs casan; si        */
/*    alguno no casa, el NBL entero pasa (no se parten NBLs).         */
/*  - Validación paranoica: adaptadores existentes y distintos,       */
/*    máscara contigua, gateway dentro de la red interna, IP          */
/*    externa fuera de ella, rango de puertos válido y de al menos    */
/*    1024 puertos. Cualquier duda: STATUS_INVALID_PARAMETER y el     */
/*    estado anterior no cambia.                                      */
/* ------------------------------------------------------------------ */

/* Entrada de OHFILTER_IOCTL_SET_CONSUME. Las direcciones IPv4 van en
 * orden de red (primer octeto primero), como en la trama. Con
 * Enabled=0 el resto de campos se ignora salvo Size/Version/Flags/
 * Reserved, que deben ser exactos/cero igual. */
typedef struct _OHFILTER_CONSUME_CONFIG {
    UINT32 Size;            /* sizeof(OHFILTER_CONSUME_CONFIG) */
    UINT32 Version;         /* OHFILTER_PROTOCOL_VERSION */
    UINT32 Enabled;         /* 0 = apagar, 1 = encender */
    UINT32 Flags;           /* debe ser 0 */
    UINT32 DownstreamIfIndex;
    UINT32 UpstreamIfIndex;
    UINT64 DownstreamNetLuid;
    UINT64 UpstreamNetLuid;
    UCHAR  InternalNetwork[4];
    UCHAR  InternalMask[4];
    UCHAR  GatewayIp[4];
    UCHAR  ExternalIp[4];
    UINT32 PortRangeStart;  /* inclusivo */
    UINT32 PortRangeEnd;    /* inclusivo */
    UINT32 Reserved;        /* debe ser 0 */
    UINT32 Reserved1;       /* debe ser 0 */
} OHFILTER_CONSUME_CONFIG;

/* Salida de SET_CONSUME: estado resultante y contadores acumulativos
 * de consumidos desde que cargó el driver (no se resetean al
 * encender/apagar). Con Enabled=0, IfIndex/NetLuid valen 0. */
typedef struct _OHFILTER_CONSUME_STATUS {
    UINT32 Size;            /* sizeof(OHFILTER_CONSUME_STATUS) */
    UINT32 Version;         /* OHFILTER_PROTOCOL_VERSION */
    UINT32 Enabled;
    UINT32 Flags;           /* debe ser 0 */
    UINT32 DownstreamIfIndex;
    UINT32 UpstreamIfIndex;
    UINT32 Reserved;        /* debe ser 0 */
    UINT32 Reserved1;       /* debe ser 0 */
    UINT64 DownstreamNetLuid;
    UINT64 UpstreamNetLuid;
    UINT64 ConsumedClient;  /* originales de cliente no indicados */
    UINT64 ConsumedUpstream;/* respuestas NAT no indicadas */
} OHFILTER_CONSUME_STATUS;

/* ------------------------------------------------------------------ */
/* Aserciones de tamaño en tiempo de compilación                       */
/*                                                                     */
/* Si alguna salta, la estructura cambió y hay que subir la versión   */
/* del protocolo y actualizar el espejo C# a la vez.                   */
/* ------------------------------------------------------------------ */

#ifdef __cplusplus
#define OHFILTER_STATIC_ASSERT(cond, name) static_assert(cond, name)
#else
#define OHFILTER_STATIC_ASSERT(cond, name) \
    typedef char ohfilter_assert_##name[(cond) ? 1 : -1]
#endif

OHFILTER_STATIC_ASSERT(sizeof(OHFILTER_REQUEST) == 8, request_size);
OHFILTER_STATIC_ASSERT(sizeof(OHFILTER_VERSION_INFO) == 24, version_size);
OHFILTER_STATIC_ASSERT(sizeof(OHFILTER_ADAPTER_COUNTERS) == 328, adapter_size);
OHFILTER_STATIC_ASSERT(sizeof(OHFILTER_COUNTERS) == 10520, counters_size);
OHFILTER_STATIC_ASSERT(sizeof(OHFILTER_CAPTURE_CONFIG) == 24, capture_config_size);
OHFILTER_STATIC_ASSERT(sizeof(OHFILTER_CAPTURE_STATUS) == 56, capture_status_size);
OHFILTER_STATIC_ASSERT(sizeof(OHFILTER_CAPTURE_RECORD) == 48, capture_record_size);
OHFILTER_STATIC_ASSERT(sizeof(OHFILTER_INJECT_REQUEST) == 40, inject_request_size);
OHFILTER_STATIC_ASSERT(sizeof(OHFILTER_INJECT_STATUS) == 48, inject_status_size);
OHFILTER_STATIC_ASSERT(sizeof(OHFILTER_CONSUME_CONFIG) == 72, consume_config_size);
OHFILTER_STATIC_ASSERT(sizeof(OHFILTER_CONSUME_STATUS) == 64, consume_status_size);

#ifdef __cplusplus
}
#endif

#endif /* OHFILTER_IOCTL_H */
