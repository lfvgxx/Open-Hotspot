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
 *  - Todas las estructuras tienen tamaño fijo, sin punteros y sin
 *    campos de tamaño variable. Los tamaños se comprueban con
 *    aserciones en tiempo de compilación al final de la cabecera.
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

/* Versión del driver v0 (informativa, devuelta por GET_VERSION). */
#define OHFILTER_DRIVER_MAJOR       0u
#define OHFILTER_DRIVER_MINOR       1u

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
    UINT32 Reserved;        /* debe ser 0 */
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

#ifdef __cplusplus
}
#endif

#endif /* OHFILTER_IOCTL_H */
