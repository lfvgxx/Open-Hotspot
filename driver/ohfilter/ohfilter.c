/*
 * ohfilter.c - ohfilter.sys: filtro ligero NDIS 6.30 (LWF) de
 * Open Hotspot, versión 0.5 (pass-through con contadores, captura
 * opcional apagada por defecto, inyección de una trama por IOCTL
 * solo a petición explícita de un administrador/SYSTEM y consumo
 * NAT opcional apagado por defecto, ver más abajo).
 *
 * Licencia: MIT. Copyright (c) 2026 Proyecto Open Hotspot.
 *
 * Clean-room: código original del proyecto, escrito únicamente a
 * partir de la documentación pública de Microsoft (NDIS 6.x filter
 * drivers, máquina de estados attach/restart/pause/detach, IOCTLs
 * METHOD_BUFFERED, IoCreateDeviceSecure con SDDL). No se
 * ha copiado código,
 * constantes internas ni diseño de ningún producto de terceros; el
 * comportamiento observable que se persigue (adjuntarse a los
 * adaptadores y contar tráfico) es el que documenta Microsoft para
 * cualquier LWF de monitorización.
 *
 * Qué hace la v0, y qué NO hace:
 *  - Se adjunta a adaptadores Ethernet/Wi-Fi (incluido el adaptador
 *    virtual Wi-Fi Direct del AP) según el INF.
 *  - Cuenta paquetes/bytes TX y RX por adaptador sin tocar ni
 *    retener ningún NET_BUFFER_LIST: pass-through inmediato.
 *  - Captura opcional (escalón 1 de la fase B): apagada por
 *    defecto; si el servicio la activa por IOCTL, copia cada
 *    NET_BUFFER a una cola global acotada (descarte contado si se
 *    llena) y el original sigue su camino intacto. Contrato y
 *    diseño de captura/inyección: docs/CAPTURA-INYECCION.md.
 *  - Inyección (escalón 2 de la fase B): un IOCTL explícito entrega
 *    una trama Ethernet completa y el driver la envía hacia la red
 *    o la indica hacia la pila local por el adaptador indicado,
 *    desde un pool NBL propio creado perezosamente en el primer
 *    inject (el camino de instalación/attach no cambia). Nada se
 *    inyecta sin ese IOCTL; sin servicio, el driver sigue siendo
 *    pass-through + captura apagada.
 *  - Expone un dispositivo de control con IOCTLs versionados para
 *    que el servicio lea contadores, drene la cola de captura e
 *    inyecte tramas.
 *  - Consumo NAT (integración T010/T011): apagado por defecto y
 *    solo con configuración explícita del servicio por IOCTL. Al
 *    encenderlo, en Receive deja de indicar a la pila local los
 *    originales que el NAT de user-mode va a traducir (salidas de
 *    cliente en el AP y respuestas al rango NAT dedicado en el
 *    upstream); la copia de captura se hace igual y el servicio
 *    inyecta el resultado. Sin consumo, la pila respondería RST /
 *    ICMP unreachable a las respuestas NAT y el NAT no funcionaría.
 *    Al cerrarse el último handle se apaga solo (fail-open).
 *  - NO hace NAT ni modifica paquetes ajenos. Sin consumo activado
 *    no descarta nada en estado Running: pass-through exacto, sin
 *    interferir con ICS. La lógica NAT vive en user-mode.
 *
 * Decisiones de diseño que conviene conocer antes de tocar esto:
 *
 *  1. Contadores con InterlockedAdd64 y lecturas atómicas con
 *     InterlockedCompareExchange64(...,0,0). Con la captura apagada
 *     (defecto) la ruta de datos no toma ningún lock: una lectura
 *     atómica por cadena y pass-through. Con la captura encendida
 *     se toma el spinlock de la cola por NET_BUFFER para copiar a
 *     un hueco preasignado; es deliberadamente simple para este
 *     escalón de prueba y se revisará antes del NAT (lotes /
 *     lock-free) si las mediciones lo piden.
 *  2. Pause correcto de verdad: aunque no retenemos NBLs, los que
 *     pasamos hacia abajo/arriba siguen "en vuelo" hasta que llega
 *     SendComplete/Return. Contamos esos pendientes y Pause no se
 *     completa hasta que llegan a cero; si no, NDIS podría llamar a
 *     Detach y liberaríamos el contexto con completaciones aún por
 *     llegar (use-after-free clásico de los LWF).
 *  3. Contexto por adaptador con refcount + evento de rundown.
 *     Detach retira el adaptador de la lista y espera a que los
 *     últimos poseedores de referencia (IOCTL en vuelo, work item de
 *     la MAC, compleción de OID interno) lo suelten antes de
 *     liberar. Así, un IOCTL concurrente con un detach es seguro.
 *  4. La MAC se obtiene con OID_802_3_CURRENT_ADDRESS desde un work
 *     item tras Restart, nunca bloqueando Restart ni Attach. La
 *     petición interna se distingue de las de protocolo comparando
 *     el puntero registrado (CAS), no con constantes mágicas en
 *     SourceReserved que un protocolo podría colisionar.
 *  5. IRQL: Send/Receive/SendComplete/Return/OIDComplete pueden
 *     llegar a DISPATCH_LEVEL; todo lo que tocan es memoria no
 *     paginada (NonPagedPoolNx vía ExAllocatePool2, compatible con
 *     HVCI) y operaciones interlocked. Attach/Detach/Pause/Restart
 *     e IOCTL llegan a PASSIVE_LEVEL; solo ahí se espera en eventos
 *     o se asigna memoria que pudiera fallar.
 *  6. Sin extensiones de MSVC: C estándar de kernel, compilable con
 *     VS+WDK (/kernel) y con clang -target x86_64-pc-windows-msvc
 *     contra cabeceras WDK >= 2004 (ExAllocatePool2). No definir una
 *     versión NDIS superior a 6.30 al compilar: el tamaño de
 *     NDIS_FILTER_DRIVER_CHARACTERISTICS depende de ello.
 */

/* Objetivo NDIS 6.30: debe definirse antes de incluir <ndis.h> para
 * que las estructuras tengan el tamaño de esa revisión (incluye los
 * handlers de OID directo, revisión 2 de características). */
#ifndef NDIS630
#define NDIS630 1
#endif

#include <ntifs.h>
#include <ndis.h>
#include <wdmsec.h> /* IoCreateDeviceSecure + SDDL_DEVOBJ_* (wdmsec.lib) */

#include "ohfilter_ioctl.h"

/* ------------------------------------------------------------------ */
/* Constantes                                                          */
/* ------------------------------------------------------------------ */

/* Etiqueta de pool "Ohfl" (visible en poolmon/WinDbg). Construida con
 * desplazamientos para evitar constantes multicaracter, que clang
 * marca con -Wmultichar. */
#define OHF_POOL_TAG \
    ((ULONG)'O' | ((ULONG)'h' << 8) | ((ULONG)'f' << 16) | ((ULONG)'l' << 24))

/* UniqueName del filtro: GUID propio del proyecto. Debe coincidir
 * exactamente con NetCfgInstanceId del INF; si cambia uno, cambia el
 * otro. */
#define OHF_UNIQUE_NAME L"{26E8C39E-08B8-4BC2-8666-480FBEFC28A7}"

/* Nombre del servicio: debe coincidir con AddService y con el valor
 * Ndi\Service del INF. El ComponentId del INF es "nt_ohfilter". */
#define OHF_SERVICE_NAME L"OpenHotspotFilter"
#define OHF_FRIENDLY_NAME L"Open Hotspot Filter"

#define OHF_DEVICE_NAME L"\\Device\\OpenHotspotFilter"
#define OHF_SYMLINK_NAME L"\\DosDevices\\OpenHotspotFilter"


/* Tiempo máximo de espera de la consulta OID de MAC en el work item.
 * Si el miniport no completa en 5 s, el work item se retira y la
 * compleción tardía libera el contexto (ver OhfMacQueryComplete). */
#define OHF_MAC_OID_TIMEOUT_100NS (-5LL * 1000LL * 1000LL * 10LL)

/* Máximo de bytes que READ_CAPTURE copia por lote con el spinlock
 * de captura tomado antes de soltarlo (M-13). Muy por encima de un
 * registro (<= ~2 KiB) para no degradar el drenaje del NAT, y muy
 * por debajo del 1 MiB que antes se copiaba de una vez. */
#define OHF_CAPTURE_READ_BATCH 16384u

/* Traza mínima de diagnóstico (attach/detach/errores IOCTL). Nunca en
 * la ruta de datos: un DbgPrint por paquete arruinaría el rendimiento
 * y llenaría el buffer del depurador. */
#define OHF_TRACE(...) \
    DbgPrintEx(DPFLTR_IHVNETWORK_ID, DPFLTR_INFO_LEVEL, \
               "ohfilter: " __VA_ARGS__)

/* ------------------------------------------------------------------ */
/* Estructuras                                                         */
/* ------------------------------------------------------------------ */

/* Contexto por módulo de filtro (uno por adaptador al que NDIS nos
 * adjunta). Todo en pool no paginado: los handlers de datos lo tocan
 * a DISPATCH_LEVEL.
 *
 * Ciclo de vida: RefCount nace a 1 en Attach (referencia del módulo
 * NDIS). Quien necesite usar el contexto fuera de un handler NDIS
 * (IOCTL, work item, compleción OID interna) toma una referencia
 * extra. Detach retira el adaptador de la lista global, suelta la
 * referencia del módulo y, si quedan referencias, espera en
 * RundownEvent antes de liberar. Nadie más libera esta memoria. */
typedef struct _OHF_ADAPTER {
    LIST_ENTRY Link;                /* lista global, bajo spinlock */
    NDIS_HANDLE FilterHandle;       /* handle del módulo NDIS */

    volatile LONG State;            /* OHFILTER_STATE_* */
    volatile LONG PausePending;     /* 1 mientras Pause espera drenaje */
    volatile LONG RefCount;
    KEVENT RundownEvent;            /* se señaliza al llegar a 0 refs */
    KEVENT PauseEvent;              /* Pause síncrono: sin NBLs en vuelo */

    /* NBLs pasados a otra capa y aún no completados/devueltos.
     * Pause no puede completarse mientras sean > 0. */
    volatile LONG OutstandingSends;
    volatile LONG OutstandingReceives;

    /* Contadores (ver semántica en ohfilter_ioctl.h). */
    volatile LONG64 TxPackets;
    volatile LONG64 TxBytes;
    volatile LONG64 RxPackets;
    volatile LONG64 RxBytes;

    volatile LONG LinkState;        /* OHFILTER_LINK_* */
    volatile LONG MacValid;         /* 1 tras escribir MacAddress */
    volatile LONG MacQueryQueued;   /* evita work items duplicados */
    UCHAR MacAddress[6];

    /* Inyección: pool NBL propio creado perezosamente en el primer
     * IOCTL INJECT (NULL hasta entonces; el camino de instalación y
     * attach no lo toca) y protegido por InjectLock en su creación.
     * Se libera en Detach tras el rundown: Pause ya drenó las
     * inyecciones en vuelo (cuentan como pendientes igual que el
     * tráfico ajeno), así que ningún NBL del pool sigue vivo. Los
     * NBLs propios se distinguen en SendComplete/Return por
     * NdisGetPoolFromNetBufferList, nunca por constantes en campos
     * reservados. */
    NDIS_HANDLE InjectPool;
    KSPIN_LOCK InjectLock;
    volatile LONG64 InjectedPackets;
    volatile LONG64 InjectFailed;

    /* Petición OID interna en vuelo, o NULL. Solo se accede con
     * operaciones interlocked de puntero: es el mecanismo que
     * distingue nuestra petición de las originadas por protocolos. */
    PVOID volatile InternalOidRequest;

    /* RequestId de esa petición (el contexto OHF_MAC_QUERY), o
     * NULL. Solo se lee/escribe con operaciones interlocked y
     * nunca se desreferencia desde aquí: sirve para poder
     * cancelarla con NdisFCancelOidRequest al vencer el timeout o
     * en Detach sin tocar la petición, que la compleción puede
     * estar liberando en otro hilo (B-06). */
    PVOID volatile InternalOidRequestId;

    /* Identidad capturada en Attach (inmutable después). Los buffers
     * de AttachParameters solo son válidos durante la llamada, por
     * eso se copian. */
    WCHAR Name[OHFILTER_NAME_CHARS];
    WCHAR InstanceName[OHFILTER_INSTANCE_CHARS];
    UINT64 NetLuid;
    UINT32 IfIndex;
    UINT32 MediaType;
    UINT32 PhysicalMediaType;
} OHF_ADAPTER;

/* Cola de captura: anillo de huecos de tamaño fijo asignado de una
 * sola vez al encender la captura (PASSIVE_LEVEL, en el IOCTL) y
 * liberado al apagarla. La ruta de datos nunca asigna memoria: si
 * no hay hueco, descarta la copia y cuenta el descarte. Los
 * registros guardan IfIndex/NetLuid copiados, nunca punteros al
 * adaptador, así un Detach no invalida lo ya capturado. */
typedef struct _OHF_CAPTURE_SLOT {
    OHFILTER_CAPTURE_RECORD Header;
    UCHAR Data[OHFILTER_CAPTURE_MAX_FRAME];
} OHF_CAPTURE_SLOT;

typedef struct _OHF_CAPTURE_QUEUE {
    ULONG Head;             /* próximo registro a leer */
    ULONG Tail;             /* próximo hueco a escribir */
    ULONG Count;            /* registros en cola */
    OHF_CAPTURE_SLOT Slots[OHFILTER_CAPTURE_CAPACITY];
} OHF_CAPTURE_QUEUE;

/* Estado global del driver. La lista de adaptadores la protege su
 * spinlock (attach/detach/IOCTL). La captura tiene el suyo: protege
 * la cola, el puntero a la cola y las estadísticas de captura.
 * CaptureEnabled se lee atómicamente en la ruta de datos para no
 * tomar el lock con la captura apagada, y se re-comprueba bajo el
 * lock antes de tocar la cola (eso hace seguro liberar la cola al
 * apagar: quien vio Enabled=1 pero aún no tomó el lock encontrará
 * Enabled=0 y cola NULL al tomarlo). */
typedef struct _OHF_GLOBALS {
    NDIS_HANDLE FilterDriverHandle;
    PDEVICE_OBJECT ControlDevice;
    BOOLEAN SymbolicLinkCreated;
    LIST_ENTRY AdapterList;
    KSPIN_LOCK AdapterListLock;
    volatile LONG OpenHandleCount;
    KSPIN_LOCK CaptureLock;
    volatile LONG CaptureEnabled;
    OHF_CAPTURE_QUEUE *CaptureQueue;    /* solo bajo CaptureLock */
    UINT64 CaptureCaptured;             /* solo bajo CaptureLock */
    UINT64 CaptureDropped;              /* solo bajo CaptureLock */
    UINT64 CaptureTruncated;            /* solo bajo CaptureLock */
    UINT64 CaptureNextSequence;         /* solo bajo CaptureLock */
    /* Consumo NAT: apagado por defecto. ConsumeConfig solo se toca
     * bajo ConsumeLock; la ruta de datos lee ConsumeEnabled
     * atomicamente y, si esta encendido y el adaptador casa, copia
     * una foto de la configuracion bajo el lock y clasifica con la
     * foto (sin retener el lock durante el parseo). */
    KSPIN_LOCK ConsumeLock;
    volatile LONG ConsumeEnabled;
    OHFILTER_CONSUME_CONFIG ConsumeConfig; /* solo bajo ConsumeLock */
    volatile LONG64 ConsumedClient;
    volatile LONG64 ConsumedUpstream;
    /* Copia de RegistryPath para registrar la etapa de init. */
    WCHAR RegistryPathBuffer[256];
    UNICODE_STRING RegistryPath;
} OHF_GLOBALS;

static OHF_GLOBALS g_Ohf;

/* Contexto de la consulta OID de MAC. RefCount = 2 al crearse: una
 * referencia del emisor (work item) y otra de la compleción. Quien
 * complete (handler de compleción, o el propio emisor si la petición
 * se completa síncronamente) libera el NDIS_OID_REQUEST; el último en
 * soltar libera este contexto y la referencia al adaptador. Así, un
 * timeout del emisor no deja punteros colgando si el miniport
 * completa tarde. */
typedef struct _OHF_MAC_QUERY {
    OHF_ADAPTER *Adapter;
    PNDIS_OID_REQUEST Request;
    KEVENT Event;
    volatile LONG RefCount;
    UCHAR Buffer[6];
} OHF_MAC_QUERY;

/* Contexto del work item que consulta la MAC tras Restart. */
typedef struct _OHF_MAC_WORK {
    PIO_WORKITEM WorkItem;
    OHF_ADAPTER *Adapter;
} OHF_MAC_WORK;

/* ------------------------------------------------------------------ */
/* Prototipos                                                          */
/* ------------------------------------------------------------------ */

static NDIS_STATUS OhfAttach(NDIS_HANDLE NdisFilterHandle,
                             NDIS_HANDLE FilterDriverContext,
                             PNDIS_FILTER_ATTACH_PARAMETERS AttachParameters);
static VOID OhfDetach(NDIS_HANDLE FilterModuleContext);
static NDIS_STATUS OhfRestart(NDIS_HANDLE FilterModuleContext,
                              PNDIS_FILTER_RESTART_PARAMETERS RestartParameters);
static NDIS_STATUS OhfPause(NDIS_HANDLE FilterModuleContext,
                            PNDIS_FILTER_PAUSE_PARAMETERS PauseParameters);
static VOID OhfSendNetBufferLists(NDIS_HANDLE FilterModuleContext,
                                  PNET_BUFFER_LIST NetBufferLists,
                                  NDIS_PORT_NUMBER PortNumber,
                                  ULONG SendFlags);
static VOID OhfSendNetBufferListsComplete(NDIS_HANDLE FilterModuleContext,
                                          PNET_BUFFER_LIST NetBufferLists,
                                          ULONG SendCompleteFlags);
static VOID OhfCancelSendNetBufferLists(NDIS_HANDLE FilterModuleContext,
                                        PVOID CancelId);
static VOID OhfReceiveNetBufferLists(NDIS_HANDLE FilterModuleContext,
                                     PNET_BUFFER_LIST NetBufferLists,
                                     NDIS_PORT_NUMBER PortNumber,
                                     ULONG NumberOfNetBufferLists,
                                     ULONG ReceiveFlags);
static VOID OhfReturnNetBufferLists(NDIS_HANDLE FilterModuleContext,
                                    PNET_BUFFER_LIST NetBufferLists,
                                    ULONG ReturnFlags);
static NDIS_STATUS OhfOidRequest(NDIS_HANDLE FilterModuleContext,
                                 PNDIS_OID_REQUEST OidRequest);
static VOID OhfOidRequestComplete(NDIS_HANDLE FilterModuleContext,
                                  PNDIS_OID_REQUEST OidRequest,
                                  NDIS_STATUS Status);
static VOID OhfDevicePnPEventNotify(NDIS_HANDLE FilterModuleContext,
                                    PNET_DEVICE_PNP_EVENT NetDevicePnPEvent);
static NDIS_STATUS OhfNetPnPEvent(NDIS_HANDLE FilterModuleContext,
                                  PNET_PNP_EVENT_NOTIFICATION NetPnPEventNotification);
static VOID OhfStatus(NDIS_HANDLE FilterModuleContext,
                      PNDIS_STATUS_INDICATION StatusIndication);
static NDIS_STATUS OhfDirectOidRequest(NDIS_HANDLE FilterModuleContext,
                                       PNDIS_OID_REQUEST OidRequest);
static VOID OhfDirectOidRequestComplete(NDIS_HANDLE FilterModuleContext,
                                        PNDIS_OID_REQUEST OidRequest,
                                        NDIS_STATUS Status);

static VOID OhfCaptureChain(OHF_ADAPTER *Adapter,
                            PNET_BUFFER_LIST Chain, UINT32 Direction);
static VOID OhfCaptureDisableAndFree(VOID);
static VOID OhfConsumeDisable(VOID);
static BOOLEAN OhfIsInjectedNbl(OHF_ADAPTER *Adapter,
                                PNET_BUFFER_LIST Nbl);
static VOID OhfFreeInjectedNbl(PNET_BUFFER_LIST Nbl);
static VOID OhfQueueMacQuery(OHF_ADAPTER *Adapter);
static VOID OhfMacWorkRoutine(PDEVICE_OBJECT DeviceObject, PVOID Context);
static VOID OhfQueryMacAddress(OHF_ADAPTER *Adapter);
static VOID OhfMacQueryComplete(OHF_MAC_QUERY *Query,
                                NDIS_STATUS Status,
                                ULONG BytesWritten);
static VOID OhfMacQueryDereference(OHF_MAC_QUERY *Query);

static NTSTATUS OhfDispatchCreateClose(PDEVICE_OBJECT DeviceObject, PIRP Irp);
static NTSTATUS OhfDispatchDeviceControl(PDEVICE_OBJECT DeviceObject, PIRP Irp);
static VOID OhfUnload(PDRIVER_OBJECT DriverObject);
static NDIS_STATUS OhfSetOptions(NDIS_HANDLE NdisFilterDriverHandle,
                                 NDIS_HANDLE FilterDriverContext);
static VOID OhfRecordInit(ULONG Stage, NTSTATUS Status);

/* ------------------------------------------------------------------ */
/* Utilidades                                                          */
/* ------------------------------------------------------------------ */

/* Lectura atómica de un LONG con barrera completa. En la ruta de
 * datos se usa para leer State tras incrementar los pendientes: la
 * pareja (incremento interlocked + lectura atómica) frente a Pause
 * (exchange de State + lectura de pendientes) garantiza que uno de
 * los dos ve el cambio del otro (patrón Dekker con operaciones
 * bloqueadas, que en x64 son barreras completas). */
static LONG OhfAtomicRead(volatile LONG *Value)
{
    return InterlockedCompareExchange(Value, 0, 0);
}

static UINT64 OhfAtomicRead64(volatile LONG64 *Value)
{
    return (UINT64)InterlockedCompareExchange64(Value, 0, 0);
}

static VOID OhfReferenceAdapter(OHF_ADAPTER *Adapter)
{
    InterlockedIncrement(&Adapter->RefCount);
}

/* Suelta una referencia. Devuelve TRUE si era la última; en ese caso
 * señaliza RundownEvent para despertar a Detach si está esperando.
 * No libera memoria: el único que libera es Detach, tras el rundown.
 * Seguro a DISPATCH_LEVEL (KeSetEvent lo es). */
static BOOLEAN OhfDereferenceAdapter(OHF_ADAPTER *Adapter)
{
    if (InterlockedDecrement(&Adapter->RefCount) == 0) {
        KeSetEvent(&Adapter->RundownEvent, IO_NO_INCREMENT, FALSE);
        return TRUE;
    }
    return FALSE;
}

/* Cuenta NBLs de la cadena, paquetes (NET_BUFFERs) y bytes
 * (DataLength) sin tocar los datos. Solo lee metadatos de las
 * estructuras, seguro a DISPATCH_LEVEL y con cualquier framing. */
static VOID OhfCountChain(PNET_BUFFER_LIST Chain,
                          ULONG *ChainCount,
                          UINT64 *Packets,
                          UINT64 *Bytes)
{
    PNET_BUFFER_LIST Nbl;
    PNET_BUFFER Nb;
    ULONG Count = 0;
    UINT64 PacketTotal = 0;
    UINT64 ByteTotal = 0;

    for (Nbl = Chain; Nbl != NULL; Nbl = NET_BUFFER_LIST_NEXT_NBL(Nbl)) {
        Count++;
        for (Nb = NET_BUFFER_LIST_FIRST_NB(Nbl);
             Nb != NULL;
             Nb = NET_BUFFER_NEXT_NB(Nb)) {
            PacketTotal++;
            ByteTotal += (UINT64)NET_BUFFER_DATA_LENGTH(Nb);
        }
    }

    if (ChainCount != NULL) {
        *ChainCount = Count;
    }
    if (Packets != NULL) {
        *Packets = PacketTotal;
    }
    if (Bytes != NULL) {
        *Bytes = ByteTotal;
    }
}

/* Pause SÍNCRONO (patrón del sample ndislwf de Microsoft y de los
 * LWF de producción): OhfPause espera en PauseEvent a que los
 * pendientes lleguen a cero y devuelve SUCCESS; nunca PENDING ni
 * NdisFPauseComplete, así no existe la ventana de completar un
 * pause antes de que NDIS sepa que es asíncrono.
 *
 * Esta función solo despierta a OhfPause cuando el último NBL en
 * vuelo se completa. Se llama desde SendComplete,
 * ReturnNetBufferLists y las rutas de compleción inmediata de
 * Send/Receive. Seguro a DISPATCH_LEVEL (KeSetEvent lo es). */
static VOID OhfMaybeCompletePause(OHF_ADAPTER *Adapter)
{
    if (OhfAtomicRead(&Adapter->State) != OHFILTER_STATE_PAUSING) {
        return;
    }
    if (OhfAtomicRead(&Adapter->PausePending) == 0) {
        return;
    }
    if (OhfAtomicRead(&Adapter->OutstandingSends) != 0 ||
        OhfAtomicRead(&Adapter->OutstandingReceives) != 0) {
        return;
    }
    KeSetEvent(&Adapter->PauseEvent, IO_NO_INCREMENT, FALSE);
}

/* Copia un NDIS_STRING a un buffer fijo con NUL final, truncando si
 * hace falta. Los nombres de AttachParameters no están garantizados
 * con NUL y solo viven durante Attach. */
static VOID OhfCopyName(WCHAR *Dest, ULONG DestChars, PNDIS_STRING Src)
{
    ULONG Chars = 0;

    if (DestChars == 0) {
        return;
    }
    if (Src != NULL && Src->Buffer != NULL && Src->Length != 0) {
        Chars = (ULONG)(Src->Length / sizeof(WCHAR));
        if (Chars > DestChars - 1) {
            Chars = DestChars - 1;
        }
        RtlCopyMemory(Dest, Src->Buffer, Chars * sizeof(WCHAR));
    }
    Dest[Chars] = L'\0';
}


/* ------------------------------------------------------------------ */
/* Captura de paquetes (driver -> user-mode)                           */
/*                                                                     */
/* Invariantes de seguridad:                                           */
/*  - Apagada por defecto; encenderla asigna la cola en el IOCTL      */
/*    (PASSIVE_LEVEL). La ruta de datos nunca asigna ni libera.       */
/*  - Copia síncrona dentro de Send/Receive, antes del pass-through   */
/*    y con los pendientes ya incrementados: Pause drena igual que    */
/*    en la v0 y no retenemos ningún NBL. Detach no puede liberar     */
/*    el adaptador mientras un handler de datos lo usa (contrato      */
/*    NDIS + drenaje de Pause), y la cola no guarda punteros a él.    */
/*  - Fail-open total: cola llena, copia imposible (MDL no mapeable)  */
/*    o captura apagada a mitad de cadena solo afectan a la copia;   */
/*    el paquete original siempre se pasa intacto.                    */
/*  - NdisGetDataBuffer maneja MDLs encadenados y DataOffset: si la   */
/*    trama es contigua devuelve un puntero a los datos originales    */
/*    (hay que copiarlos al hueco) y si no lo es, copia él mismo al   */
/*    buffer que le pasamos (el hueco) y devuelve ese puntero.       */
/*    Nunca caminamos MDLs a mano ni asumimos contigüidad.            */
/*  - IRQL: Send/Receive pueden llegar a DISPATCH_LEVEL; todo lo      */
/*    tocado es pool no paginado y el spinlock es el mecanismo        */
/*    estándar a ese IRQL. KeQueryInterruptTime también es seguro.    */
/*  - Coste con captura encendida: un spinlock + copia de hasta       */
/*    2048 bytes por NET_BUFFER. Aceptable para este escalón de       */
/*    prueba (ohfilterctl capture); antes del NAT habrá que medir     */
/*    y probablemente pasar a lotes o a un anillo sin lock.           */
/* ------------------------------------------------------------------ */

static VOID OhfCaptureChain(OHF_ADAPTER *Adapter,
                            PNET_BUFFER_LIST Chain, UINT32 Direction)
{
    PNET_BUFFER_LIST Nbl;
    PNET_BUFFER Nb;

    if (OhfAtomicRead(&g_Ohf.CaptureEnabled) == 0) {
        return; /* camino normal: coste cero más allá de esta lectura */
    }

    for (Nbl = Chain; Nbl != NULL; Nbl = NET_BUFFER_LIST_NEXT_NBL(Nbl)) {
        for (Nb = NET_BUFFER_LIST_FIRST_NB(Nbl); Nb != NULL;
             Nb = NET_BUFFER_NEXT_NB(Nb)) {
            ULONG OriginalLength = NET_BUFFER_DATA_LENGTH(Nb);
            ULONG CapturedLength = OriginalLength;
            OHF_CAPTURE_QUEUE *Queue;
            OHF_CAPTURE_SLOT *Slot;
            PVOID Source;
            KIRQL OldIrql;

            if (CapturedLength > OHFILTER_CAPTURE_MAX_FRAME) {
                CapturedLength = OHFILTER_CAPTURE_MAX_FRAME;
            }

            KeAcquireSpinLock(&g_Ohf.CaptureLock, &OldIrql);
            Queue = g_Ohf.CaptureQueue;
            if (OhfAtomicRead(&g_Ohf.CaptureEnabled) == 0 ||
                Queue == NULL) {
                /* Apagada (y quizá liberada) entre la lectura inicial
                 * y el lock: no tocar nada. */
                KeReleaseSpinLock(&g_Ohf.CaptureLock, OldIrql);
                return;
            }
            if (Queue->Count >= OHFILTER_CAPTURE_CAPACITY) {
                g_Ohf.CaptureDropped++;
                KeReleaseSpinLock(&g_Ohf.CaptureLock, OldIrql);
                continue;
            }

            Slot = &Queue->Slots[Queue->Tail];
            Source = (CapturedLength == 0)
                ? NULL
                : NdisGetDataBuffer(Nb, CapturedLength, Slot->Data,
                                    1, 0);
            if (CapturedLength != 0 && Source == NULL) {
                /* MDL no mapeable a este IRQL: se pierde la copia,
                 * nunca el paquete. */
                g_Ohf.CaptureDropped++;
                KeReleaseSpinLock(&g_Ohf.CaptureLock, OldIrql);
                continue;
            }
            if (Source != NULL && Source != (PVOID)Slot->Data) {
                RtlCopyMemory(Slot->Data, Source, CapturedLength);
            }

            RtlZeroMemory(&Slot->Header, sizeof(Slot->Header));
            Slot->Header.RecordSize =
                (UINT32)(sizeof(OHFILTER_CAPTURE_RECORD) +
                         CapturedLength);
            Slot->Header.Direction = Direction;
            Slot->Header.IfIndex = Adapter->IfIndex;
            Slot->Header.OriginalLength = OriginalLength;
            Slot->Header.CapturedLength = CapturedLength;
            if (OriginalLength > CapturedLength) {
                Slot->Header.Flags |= OHFILTER_CAPTURE_FLAG_TRUNCATED;
                g_Ohf.CaptureTruncated++;
            }
            Slot->Header.Sequence = g_Ohf.CaptureNextSequence++;
            Slot->Header.Timestamp100ns =
                (UINT64)KeQueryInterruptTime();
            Slot->Header.NetLuid = Adapter->NetLuid;

            Queue->Tail =
                (Queue->Tail + 1) % OHFILTER_CAPTURE_CAPACITY;
            Queue->Count++;
            g_Ohf.CaptureCaptured++;
            KeReleaseSpinLock(&g_Ohf.CaptureLock, OldIrql);
        }
    }
}

/* Apaga la captura y libera la cola. Solo PASSIVE_LEVEL (IOCTL,
 * cierre del último handle, Unload). Publica Enabled=0 y cola=NULL
 * bajo el lock antes de liberar fuera de él: un handler de datos
 * que hubiera leído Enabled=1 y esperara el lock verá el estado
 * apagado y no tocará la memoria liberada. Lo que quedara en cola
 * se descarta: quien captura debe drenar antes de apagar. */
static VOID OhfCaptureDisableAndFree(VOID)
{
    OHF_CAPTURE_QUEUE *Queue;
    KIRQL OldIrql;

    KeAcquireSpinLock(&g_Ohf.CaptureLock, &OldIrql);
    InterlockedExchange(&g_Ohf.CaptureEnabled, 0);
    Queue = g_Ohf.CaptureQueue;
    g_Ohf.CaptureQueue = NULL;
    KeReleaseSpinLock(&g_Ohf.CaptureLock, OldIrql);

    if (Queue != NULL) {
        ExFreePoolWithTag(Queue, OHF_POOL_TAG);
    }
}

/* ------------------------------------------------------------------ */
/* Consumo NAT (driver 0.4)                                            */
/*                                                                     */
/* Invariantes de seguridad:                                           */
/*  - Apagado por defecto; solo lo enciende un IOCTL explicito tras    */
/*    la ACL SYSTEM/administradores, con validacion completa y         */
/*    adaptadores existentes. Al cerrarse el ultimo handle (servicio   */
/*    muerto incluido) se apaga solo: fail-open a pass-through.         */
/*  - Solo afecta a Receive en los dos adaptadores configurados y     */
/*    solo a los paquetes que casan con las reglas del contrato        */
/*    (ohfilter_ioctl.h / docs/INTEGRACION-NAT.md), que son las        */
/*    mismas que clasifica el router de user-mode. Todo lo demas       */
/*    sigue pass-through intacto, incluida la copia de captura, que    */
/*    se hace antes de consumir.                                       */
/*  - No se retienen NBLs: los consumidos se devuelven al miniport     */
/*    en el mismo handler (o no se indican, si venian con RESOURCES,   */
/*    caso en el que la propiedad vuelve sola al retornar). Un NBL     */
/*    solo se consume si TODOS sus NET_BUFFERs casan.                  */
/*  - Parseo defensivo de cabeceras con NdisGetDataBuffer sobre un     */
/*    buffer de pila acotado; cualquier duda = no consumir (pass).     */
/*    Sin asignaciones ni locks retenidos durante el parseo: foto de   */
/*    la configuracion bajo spinlock y clasificacion con la foto.      */
/* ------------------------------------------------------------------ */

typedef struct _OHF_CONSUME_SNAPSHOT {
    BOOLEAN IsDownstream;
    UINT32 InternalNetwork; /* IPv4 en orden de host (a<<24|b<<16|..) */
    UINT32 InternalMask;
    UINT32 GatewayIp;
    UINT32 ExternalIp;
    UINT32 PortRangeStart;
    UINT32 PortRangeEnd;
} OHF_CONSUME_SNAPSHOT;

static UINT32 OhfIpv4FromBytes(const UCHAR *Bytes)
{
    return ((UINT32)Bytes[0] << 24) | ((UINT32)Bytes[1] << 16) |
           ((UINT32)Bytes[2] << 8) | (UINT32)Bytes[3];
}

/* Apaga el consumo y olvida la configuracion. Solo PASSIVE_LEVEL
 * (IOCTL, cierre del ultimo handle, Unload). La ruta de datos que
 * ya hubiera tomado una foto clasifica con ella una ultima cadena:
 * es inocuo (el servicio que la pidio ya no esta o la apago). */
static VOID OhfConsumeDisable(VOID)
{
    KIRQL OldIrql;

    KeAcquireSpinLock(&g_Ohf.ConsumeLock, &OldIrql);
    InterlockedExchange(&g_Ohf.ConsumeEnabled, 0);
    RtlZeroMemory(&g_Ohf.ConsumeConfig, sizeof(g_Ohf.ConsumeConfig));
    KeReleaseSpinLock(&g_Ohf.ConsumeLock, OldIrql);
}

/* Si el consumo esta encendido y este adaptador es uno de los dos
 * configurados, rellena la foto y devuelve TRUE. */
static BOOLEAN OhfConsumeSnapshotFor(OHF_ADAPTER *Adapter,
                                     OHF_CONSUME_SNAPSHOT *Snapshot)
{
    OHFILTER_CONSUME_CONFIG *Config;
    BOOLEAN Matches = FALSE;
    KIRQL OldIrql;

    if (OhfAtomicRead(&g_Ohf.ConsumeEnabled) == 0) {
        return FALSE; /* camino normal: coste cero */
    }
    KeAcquireSpinLock(&g_Ohf.ConsumeLock, &OldIrql);
    Config = &g_Ohf.ConsumeConfig;
    if (OhfAtomicRead(&g_Ohf.ConsumeEnabled) != 0) {
        if (Adapter->IfIndex == Config->DownstreamIfIndex &&
            Adapter->NetLuid == Config->DownstreamNetLuid) {
            Snapshot->IsDownstream = TRUE;
            Matches = TRUE;
        } else if (Adapter->IfIndex == Config->UpstreamIfIndex &&
                   Adapter->NetLuid == Config->UpstreamNetLuid) {
            Snapshot->IsDownstream = FALSE;
            Matches = TRUE;
        }
        if (Matches) {
            Snapshot->InternalNetwork =
                OhfIpv4FromBytes(Config->InternalNetwork);
            Snapshot->InternalMask =
                OhfIpv4FromBytes(Config->InternalMask);
            Snapshot->GatewayIp = OhfIpv4FromBytes(Config->GatewayIp);
            Snapshot->ExternalIp = OhfIpv4FromBytes(Config->ExternalIp);
            Snapshot->PortRangeStart = Config->PortRangeStart;
            Snapshot->PortRangeEnd = Config->PortRangeEnd;
        }
    }
    KeReleaseSpinLock(&g_Ohf.ConsumeLock, OldIrql);
    return Matches;
}

/* TRUE si este NET_BUFFER es trafico NAT que no debe indicarse a la
 * pila local segun la foto. Ante cualquier duda, FALSE (pass). */
static BOOLEAN OhfNetBufferShouldConsume(PNET_BUFFER Nb,
                                         const OHF_CONSUME_SNAPSHOT *Snap)
{
    /* Ethernet (14) + 2 VLAN (8) + IPv4 con opciones (60) + puerto
     * destino/id ICMP (6) = 88; 96 deja margen. */
    UCHAR Head[96];
    ULONG Length = NET_BUFFER_DATA_LENGTH(Nb);
    ULONG Wanted;
    PVOID Source;
    ULONG Offset;
    UINT32 EtherType;
    ULONG Ihl;
    UINT32 SrcIp;
    UINT32 DstIp;
    UINT32 Frag;
    UCHAR Protocol;

    if (Length < 14) {
        return FALSE;
    }
    Wanted = (Length < sizeof(Head)) ? Length : (ULONG)sizeof(Head);
    Source = NdisGetDataBuffer(Nb, Wanted, Head, 1, 0);
    if (Source == NULL) {
        return FALSE;
    }
    if (Source != (PVOID)Head) {
        RtlCopyMemory(Head, Source, Wanted);
    }

    Offset = 12;
    EtherType = ((UINT32)Head[Offset] << 8) | Head[Offset + 1];
    while ((EtherType == 0x8100 || EtherType == 0x88A8) &&
           Offset + 6 <= Wanted) {
        Offset += 4;
        EtherType = ((UINT32)Head[Offset] << 8) | Head[Offset + 1];
    }
    if (EtherType != 0x0800) {
        return FALSE; /* ARP y demas: la pila local lo atiende */
    }
    Offset += 2; /* inicio de la cabecera IPv4 */
    if (Wanted < Offset + 20 || (Head[Offset] >> 4) != 4) {
        return FALSE;
    }
    Ihl = (ULONG)(Head[Offset] & 0x0F) * 4;
    if (Ihl < 20 || Wanted < Offset + Ihl) {
        return FALSE;
    }
    SrcIp = OhfIpv4FromBytes(&Head[Offset + 12]);
    DstIp = OhfIpv4FromBytes(&Head[Offset + 16]);
    Protocol = Head[Offset + 9];

    if (Snap->IsDownstream) {
        /* Salida de cliente: origen interno (no la gateway) y
         * destino fuera de la red interna, no multicast/broadcast.
         * DHCP, DNS a la gateway, cliente a cliente y mDNS/SSDP
         * local pasan a la pila, que los atiende. */
        if ((SrcIp & Snap->InternalMask) != Snap->InternalNetwork ||
            SrcIp == Snap->GatewayIp) {
            return FALSE;
        }
        if ((DstIp & Snap->InternalMask) == Snap->InternalNetwork ||
            (DstIp >> 28) == 0xE || DstIp == 0xFFFFFFFFu) {
            return FALSE;
        }
        return TRUE;
    }

    /* Upstream: respuesta NAT si va a la IP externa y al rango de
     * puertos dedicado. El trafico propio del PC usa puertos
     * efimeros >= 49152, fuera del rango: pasa intacto. */
    if (DstIp != Snap->ExternalIp) {
        return FALSE;
    }
    Frag = ((UINT32)Head[Offset + 6] << 8) | Head[Offset + 7];
    if ((Frag & 0x2000) != 0 || (Frag & 0x1FFF) != 0) {
        return FALSE; /* fragmento: sin puerto visible, no consumir */
    }
    if (Protocol == 6 || Protocol == 17) { /* TCP / UDP */
        UINT32 DstPort;
        if (Wanted < Offset + Ihl + 4) {
            return FALSE;
        }
        DstPort = ((UINT32)Head[Offset + Ihl + 2] << 8) |
                  Head[Offset + Ihl + 3];
        return DstPort >= Snap->PortRangeStart &&
               DstPort <= Snap->PortRangeEnd;
    }
    if (Protocol == 1) { /* ICMP echo reply: el id hace de puerto */
        UINT32 Id;
        if (Wanted < Offset + Ihl + 6 || Head[Offset + Ihl] != 0) {
            return FALSE;
        }
        Id = ((UINT32)Head[Offset + Ihl + 4] << 8) |
             Head[Offset + Ihl + 5];
        return Id >= Snap->PortRangeStart && Id <= Snap->PortRangeEnd;
    }
    return FALSE;
}

/* TRUE si todos los NET_BUFFERs del NBL casan (y hay al menos uno).
 * No partimos NBLs: si alguno no casa, el NBL entero pasa. */
static BOOLEAN OhfNblShouldConsume(PNET_BUFFER_LIST Nbl,
                                   const OHF_CONSUME_SNAPSHOT *Snap)
{
    PNET_BUFFER Nb;
    BOOLEAN Any = FALSE;

    for (Nb = NET_BUFFER_LIST_FIRST_NB(Nbl); Nb != NULL;
         Nb = NET_BUFFER_NEXT_NB(Nb)) {
        Any = TRUE;
        if (!OhfNetBufferShouldConsume(Nb, Snap)) {
            return FALSE;
        }
    }
    return Any;
}

/* ------------------------------------------------------------------ */
/* Inyección de paquetes (user-mode -> driver)                         */
/*                                                                     */
/* Invariantes de seguridad:                                           */
/*  - Solo por IOCTL explícito tras la ACL SYSTEM/administradores.    */
/*    Ningún camino automático (attach, restart, captura, tráfico     */
/*    ajeno) inyecta nada: sin servicio, pass-through intacto.        */
/*  - Una trama por llamada, copiada a memoria propia no paginada     */
/*    con su MDL y un NBL del pool propio del adaptador (creado       */
/*    perezosamente en el primer inject, a PASSIVE_LEVEL en el        */
/*    IOCTL: el camino de instalación/attach no cambia). Nunca se     */
/*    retienen buffers de user-mode.                                  */
/*  - Los NBLs propios se distinguen en SendComplete/Return por       */
/*    NdisGetPoolFromNetBufferList == InjectPool del adaptador,       */
/*    nunca por constantes en campos reservados que un protocolo o    */
/*    miniport pudiera colisionar. Las cadenas de compleción pueden   */
/*    mezclar NBLs propios y ajenos: se separan uno a uno, los        */
/*    ajenos siguen su camino exacto de la v0 y los propios se        */
/*    liberan aquí (NBL + MDL + buffer + contexto).                   */
/*  - Una inyección en vuelo cuenta como pendiente de Pause igual     */
/*    que el tráfico ajeno (OutstandingSends/Receives, con el mismo   */
/*    orden anti-carrera incremento->lectura de State): Pause no se   */
/*    completa con inyecciones en vuelo y Detach libera el pool tras  */
/*    el rundown, sin NBLs vivos. Inyectar en un adaptador no         */
/*    Running falla limpio y no encola nada para después.             */
/*  - La trama inyectada cuenta en TX/RX y se copia a la captura si   */
/*    está encendida, igual que el tráfico ajeno: así el servicio     */
/*    (y ohfilterctl inject-test) puede verificar lo que inyectó.     */
/*    Ojo: inyectar hacia arriba una trama que el servicio luego      */
/*    capture y reinyecte sería un bucle del servicio, no del         */
/*    driver; el NAT deberá clasificar por dirección/origen.          */
/* ------------------------------------------------------------------ */

/* Contexto de una inyección en vuelo. Su puntero viaja en el área de
 * contexto del NBL (16 B reservados al asignarlo). Lo
 * libera quien completa/devuelve el NBL (SendComplete hacia abajo,
 * Return hacia arriba), o el propio IOCTL si la inyección se
 * rechaza antes de entregar el NBL a NDIS. No guarda puntero al
 * adaptador: la compleción lo recibe como FilterModuleContext y la
 * vida del adaptador la garantizan Pause (drena pendientes) y el
 * rundown de Detach. */
typedef struct _OHF_INJECT_CONTEXT {
    PVOID Buffer;       /* trama copiada, pool no paginado propio */
    PMDL Mdl;           /* MDL sobre Buffer */
    ULONG Length;       /* bytes de trama */
    UINT32 Direction;   /* OHFILTER_INJECT_DIR_* */
} OHF_INJECT_CONTEXT;

static BOOLEAN OhfIsInjectedNbl(OHF_ADAPTER *Adapter,
                                PNET_BUFFER_LIST Nbl)
{
    NDIS_HANDLE Pool = (NDIS_HANDLE)InterlockedCompareExchangePointer(
        (PVOID volatile *)&Adapter->InjectPool, NULL, NULL);

    /* Sin pool creado no puede existir ningún NBL propio. */
    return Pool != NULL &&
           NdisGetPoolFromNetBufferList(Nbl) == Pool;
}

/* Libera un NBL propio y todo lo suyo. Seguro a DISPATCH_LEVEL
 * (compleciones) y a PASSIVE_LEVEL (rechazo en el IOCTL). */
static VOID OhfFreeInjectedNbl(PNET_BUFFER_LIST Nbl)
{
    OHF_INJECT_CONTEXT *Context = NULL;

    /* Solo leer el contexto si el NBL trae sitio para él (con el
     * pool corregido siempre lo trae; si no, se fuga el contexto
     * antes que leer/escribir fuera del área reservada, C-01). */
    if (NET_BUFFER_LIST_CONTEXT_DATA_SIZE(Nbl) >= sizeof(Context)) {
        RtlCopyMemory(&Context, NET_BUFFER_LIST_CONTEXT_DATA_START(Nbl),
                      sizeof(Context));
    }
    /* Primero el NBL (libera también su NET_BUFFER, asignado por el
     * pool con fAllocateNetBuffer); después MDL, buffer y contexto,
     * que son nuestros y NDIS no los toca. */
    NdisFreeNetBufferList(Nbl);
    if (Context != NULL) {
        if (Context->Mdl != NULL) {
            NdisFreeMdl(Context->Mdl);
        }
        if (Context->Buffer != NULL) {
            ExFreePoolWithTag(Context->Buffer, OHF_POOL_TAG);
        }
        ExFreePoolWithTag(Context, OHF_POOL_TAG);
    }
}

/* Crea el pool NBL propio del adaptador si aún no existe. Solo
 * PASSIVE_LEVEL (IOCTL INJECT, con referencia al adaptador tomada:
 * Detach esperará el rundown antes de liberar adaptador y pool).
 * La asignación se hace fuera del spinlock; si dos IOCTLs compiten,
 * el perdedor libera su pool y usa el del ganador. */
static NDIS_HANDLE OhfInjectEnsurePool(OHF_ADAPTER *Adapter)
{
    NET_BUFFER_LIST_POOL_PARAMETERS Parameters;
    NDIS_HANDLE Pool;
    NDIS_HANDLE Existing;
    KIRQL OldIrql;

    KeAcquireSpinLock(&Adapter->InjectLock, &OldIrql);
    Pool = Adapter->InjectPool;
    KeReleaseSpinLock(&Adapter->InjectLock, OldIrql);
    if (Pool != NULL) {
        return Pool;
    }

    RtlZeroMemory(&Parameters, sizeof(Parameters));
    Parameters.Header.Type = NDIS_OBJECT_TYPE_DEFAULT;
    Parameters.Header.Revision =
        NET_BUFFER_LIST_POOL_PARAMETERS_REVISION_1;
    Parameters.Header.Size =
        NDIS_SIZEOF_NET_BUFFER_LIST_POOL_PARAMETERS_REVISION_1;
    Parameters.ProtocolId = 0; /* sin protocolo: somos un filtro */
    Parameters.fAllocateNetBuffer = TRUE;
    /* Contexto por NBL al asignar (16 B: múltiplo de
     * MEMORY_ALLOCATION_ALIGNMENT, como exige la documentación de
     * NdisAllocateNetBufferAndNetBufferList; guardamos un puntero).
     * Debe coincidir con lo pedido al asignar cada NBL: pedir más
     * contexto del reservado en el pool viola el contrato de NDIS
     * (auditoría externa 2026-12-28, C-01: aquí decía 16 en el
     * comentario pero el código ponía 0). */
    Parameters.ContextSize = 16;
    Parameters.PoolTag = OHF_POOL_TAG;
    Parameters.DataSize = 0; /* la trama va en MDL propio, no en el pool */

    Pool = NdisAllocateNetBufferListPool(Adapter->FilterHandle,
                                         &Parameters);
    if (Pool == NULL) {
        return NULL;
    }

    KeAcquireSpinLock(&Adapter->InjectLock, &OldIrql);
    Existing = Adapter->InjectPool;
    if (Existing == NULL) {
        Adapter->InjectPool = Pool;
        Existing = Pool;
        Pool = NULL;
    }
    KeReleaseSpinLock(&Adapter->InjectLock, OldIrql);

    if (Pool != NULL) {
        NdisFreeNetBufferListPool(Pool); /* perdimos la carrera */
    }
    return Existing;
}

/* ------------------------------------------------------------------ */
/* Máquina de estados NDIS: Attach / Restart / Pause / Detach          */
/*                                                                     */
/* Transiciones que garantiza NDIS (documentación pública):           */
/*   Attach -> Restart (Running) -> Pause (Paused) -> Restart ...     */
/*   Pause -> Detach (solo desde Paused, sin NBLs en vuelo si el      */
/*   pause se completó bien). Attach/Detach/Pause/Restart llegan a    */
/*   PASSIVE_LEVEL y NDIS los serializa por módulo.                   */
/* ------------------------------------------------------------------ */

/* Attach: asigna el contexto, captura la identidad del adaptador y
 * se publica en la lista global. Si devolvemos error, NDIS NO llama
 * a Detach, así que hay que liberar todo lo asignado aquí. No se
 * emite ningún OID en Attach: la pila aún no está en marcha y la MAC
 * se pedirá tras Restart desde un work item. */
static NDIS_STATUS OhfAttach(NDIS_HANDLE NdisFilterHandle,
                             NDIS_HANDLE FilterDriverContext,
                             PNDIS_FILTER_ATTACH_PARAMETERS AttachParameters)
{
    OHF_ADAPTER *Adapter;
    NDIS_FILTER_ATTRIBUTES Attributes;
    NDIS_STATUS Status;
    KIRQL OldIrql;

    UNREFERENCED_PARAMETER(FilterDriverContext);

    if (AttachParameters == NULL) {
        return NDIS_STATUS_INVALID_PARAMETER;
    }

    /* ExAllocatePool2 con POOL_FLAG_NON_PAGED: memoria no paginada y
     * no ejecutable (NX, requisito HVCI), inicializada a cero. */
    Adapter = (OHF_ADAPTER *)ExAllocatePool2(POOL_FLAG_NON_PAGED,
                                             sizeof(OHF_ADAPTER),
                                             OHF_POOL_TAG);
    if (Adapter == NULL) {
        /* FilterRunType opcional en el INF: si el attach falla, el
         * adaptador sigue funcionando sin nosotros. Fail-open es lo
         * correcto para un driver que solo cuenta. */
        return NDIS_STATUS_RESOURCES;
    }

    Adapter->FilterHandle = NdisFilterHandle;
    Adapter->State = OHFILTER_STATE_PAUSED; /* hasta el primer Restart */
    Adapter->RefCount = 1;                  /* referencia del módulo */
    KeInitializeEvent(&Adapter->RundownEvent, NotificationEvent, FALSE);
    KeInitializeEvent(&Adapter->PauseEvent, NotificationEvent, FALSE);
    KeInitializeSpinLock(&Adapter->InjectLock);

    OhfCopyName(Adapter->Name, OHFILTER_NAME_CHARS,
                AttachParameters->BaseMiniportName);
    OhfCopyName(Adapter->InstanceName, OHFILTER_INSTANCE_CHARS,
                AttachParameters->BaseMiniportInstanceName);
    Adapter->NetLuid = AttachParameters->BaseMiniportNetLuid.Value;
    Adapter->IfIndex = (UINT32)AttachParameters->BaseMiniportIfIndex;
    Adapter->MediaType = (UINT32)AttachParameters->MiniportMediaType;
    Adapter->PhysicalMediaType =
        (UINT32)AttachParameters->MiniportPhysicalMediaType;

    switch (AttachParameters->MediaConnectState) {
    case MediaConnectStateConnected:
        Adapter->LinkState = OHFILTER_LINK_CONNECTED;
        break;
    case MediaConnectStateDisconnected:
        Adapter->LinkState = OHFILTER_LINK_DISCONNECTED;
        break;
    default:
        Adapter->LinkState = OHFILTER_LINK_UNKNOWN;
        break;
    }

    RtlZeroMemory(&Attributes, sizeof(Attributes));
    Attributes.Header.Type = NDIS_OBJECT_TYPE_FILTER_ATTRIBUTES;
    Attributes.Header.Revision = NDIS_FILTER_ATTRIBUTES_REVISION_1;
    Attributes.Header.Size = sizeof(NDIS_FILTER_ATTRIBUTES);
    Attributes.Flags = 0;

    Status = NdisFSetAttributes(NdisFilterHandle, Adapter, &Attributes);
    if (Status != NDIS_STATUS_SUCCESS) {
        ExFreePoolWithTag(Adapter, OHF_POOL_TAG);
        return Status;
    }

    /* A partir de aquí no hay camino de error: publicar en la lista
     * y devolver éxito. Restart puede llegar en cuanto retornemos. */
    KeAcquireSpinLock(&g_Ohf.AdapterListLock, &OldIrql);
    InsertTailList(&g_Ohf.AdapterList, &Adapter->Link);
    KeReleaseSpinLock(&g_Ohf.AdapterListLock, OldIrql);

    OHF_TRACE("attach %ws (%ws) ifindex=%u media=%u phys=%u\n",
              Adapter->InstanceName, Adapter->Name, Adapter->IfIndex,
              Adapter->MediaType, Adapter->PhysicalMediaType);
    return NDIS_STATUS_SUCCESS;
}

/* Detach: NDIS lo llama solo tras un Pause completado, así que no
 * quedan NBLs en vuelo ni llegarán más handlers de datos. Aun así
 * puede haber referencias vivas de IOCTL/work item/OID interno: se
 * retira de la lista (ningún IOCTL nuevo lo verá), se suelta la
 * referencia del módulo y se espera el rundown antes de liberar.
 * PASSIVE_LEVEL, esperar es legal. Si queda un OID interno de MAC
 * en vuelo se cancela (B-06) para que complete ya; aun así la
 * espera no se abandona liberando memoria, porque eso sería un
 * use-after-free si la compleción llega tarde. */
static VOID OhfDetach(NDIS_HANDLE FilterModuleContext)
{
    OHF_ADAPTER *Adapter = (OHF_ADAPTER *)FilterModuleContext;
    KIRQL OldIrql;

    InterlockedExchange(&Adapter->State, OHFILTER_STATE_DETACHING);

    KeAcquireSpinLock(&g_Ohf.AdapterListLock, &OldIrql);
    RemoveEntryList(&Adapter->Link);
    KeReleaseSpinLock(&g_Ohf.AdapterListLock, OldIrql);

    OHF_TRACE("detach %ws ifindex=%u tx=%I64u/%I64u rx=%I64u/%I64u\n",
              Adapter->InstanceName, Adapter->IfIndex,
              OhfAtomicRead64(&Adapter->TxPackets),
              OhfAtomicRead64(&Adapter->TxBytes),
              OhfAtomicRead64(&Adapter->RxPackets),
              OhfAtomicRead64(&Adapter->RxBytes));

    /* Si queda un OID interno de MAC en vuelo, cancelarlo para que
     * complete ya en vez de esperar a un miniport que quizá nunca
     * responda (B-06). El RequestId se lee atómicamente y nunca se
     * desreferencia: la compleción puede estar liberando el
     * contexto en otro hilo, y cancelar un id ya completado es un
     * no-op. */
    {
        PVOID RequestId = InterlockedCompareExchangePointer(
            &Adapter->InternalOidRequestId, NULL, NULL);

        if (RequestId != NULL) {
            NdisFCancelOidRequest(Adapter->FilterHandle, RequestId);
        }
    }

    if (!OhfDereferenceAdapter(Adapter)) {
        /* Esperar el rundown en plazos acotados, re-cancelando el
         * OID interno en cada plazo. No se libera el adaptador al
         * vencer un plazo: la compleción tardía lo tocaría
         * (use-after-free) y el driver podría descargarse con la
         * compleción aún por entrar en nuestro código. La
         * cancelación es lo que acota la espera en la práctica,
         * porque obliga a NDIS/miniport a completar la petición. */
        for (;;) {
            LARGE_INTEGER WaitTimeout;
            NTSTATUS WaitStatus;
            PVOID RequestId;

            WaitTimeout.QuadPart = OHF_MAC_OID_TIMEOUT_100NS;
            WaitStatus = KeWaitForSingleObject(&Adapter->RundownEvent,
                                               Executive, KernelMode,
                                               FALSE, &WaitTimeout);
            if (WaitStatus != STATUS_TIMEOUT) {
                break;
            }
            OHF_TRACE("detach %ws esperando rundown; re-cancelando "
                      "OID interno si sigue en vuelo\n",
                      Adapter->InstanceName);
            RequestId = InterlockedCompareExchangePointer(
                &Adapter->InternalOidRequestId, NULL, NULL);
            if (RequestId != NULL) {
                NdisFCancelOidRequest(Adapter->FilterHandle, RequestId);
            }
        }
    }
    /* Tras el rundown nadie más puede inyectar en este adaptador y
     * Pause ya drenó las inyecciones en vuelo: el pool propio (si
     * se llegó a crear) no tiene NBLs vivos y se puede liberar. */
    if (Adapter->InjectPool != NULL) {
        NdisFreeNetBufferListPool(Adapter->InjectPool);
        Adapter->InjectPool = NULL;
    }
    ExFreePoolWithTag(Adapter, OHF_POOL_TAG);
}

/* Restart: la ruta de datos se abre. No bloqueamos esperando la MAC;
 * se encola un work item si aún no la tenemos. */
static NDIS_STATUS OhfRestart(NDIS_HANDLE FilterModuleContext,
                              PNDIS_FILTER_RESTART_PARAMETERS RestartParameters)
{
    OHF_ADAPTER *Adapter = (OHF_ADAPTER *)FilterModuleContext;

    UNREFERENCED_PARAMETER(RestartParameters);

    InterlockedExchange(&Adapter->PausePending, 0);
    InterlockedExchange(&Adapter->State, OHFILTER_STATE_RUNNING);

    if (OhfAtomicRead(&Adapter->MacValid) == 0) {
        OhfQueueMacQuery(Adapter);
    }
    return NDIS_STATUS_SUCCESS;
}

/* Pause SÍNCRONO: cerramos la puerta a nuevos envíos/recepciones
 * (los handlers de datos comprueban State y completan/devuelven de
 * inmediato si no estamos Running) y esperamos aquí, a PASSIVE_LEVEL,
 * a que los NBLs ya pasados a otra capa se completen. Devolvemos
 * SUCCESS solo con los contadores a cero; nunca PENDING.
 *
 * Orden anti-carrera: se limpia el evento y se marca PausePending
 * ANTES de publicar PAUSING y de leer los pendientes. Un handler de
 * datos que incrementó pendientes antes de ver PAUSING completará su
 * NBL y llamará a OhfMaybeCompletePause, que señaliza el evento; uno
 * que llegue después ve PAUSING y completa/devuelve de inmediato sin
 * dejar pendientes. El bucle re-comprueba los contadores tras cada
 * despertar, así una señalización espuria o anticipada no basta. */
static NDIS_STATUS OhfPause(NDIS_HANDLE FilterModuleContext,
                            PNDIS_FILTER_PAUSE_PARAMETERS PauseParameters)
{
    OHF_ADAPTER *Adapter = (OHF_ADAPTER *)FilterModuleContext;

    UNREFERENCED_PARAMETER(PauseParameters);

    KeClearEvent(&Adapter->PauseEvent);
    InterlockedExchange(&Adapter->PausePending, 1);
    InterlockedExchange(&Adapter->State, OHFILTER_STATE_PAUSING);

    while (OhfAtomicRead(&Adapter->OutstandingSends) != 0 ||
           OhfAtomicRead(&Adapter->OutstandingReceives) != 0) {
        KeWaitForSingleObject(&Adapter->PauseEvent, Executive,
                              KernelMode, FALSE, NULL);
        KeClearEvent(&Adapter->PauseEvent);
    }

    InterlockedExchange(&Adapter->PausePending, 0);
    InterlockedExchange(&Adapter->State, OHFILTER_STATE_PAUSED);
    return NDIS_STATUS_SUCCESS;
}

/* ------------------------------------------------------------------ */
/* Ruta de datos: pass-through inmediato con conteo                    */
/*                                                                     */
/* Patrón común Send/Receive: primero se incrementa el contador de    */
/* pendientes y DESPUÉS se lee State. Junto con el orden inverso en   */
/* Pause, esto cierra la carrera en la que Pause completa mientras    */
/* un envío está a punto de pasar hacia abajo (ver OhfAtomicRead).    */
/* Si no estamos Running, completamos/devolvemos nosotros mismos con  */
/* NDIS_STATUS_PAUSED, como exige el contrato NDIS, y no contamos     */
/* ese tráfico (no atravesó el filtro).                               */
/* ------------------------------------------------------------------ */

static VOID OhfSendNetBufferLists(NDIS_HANDLE FilterModuleContext,
                                  PNET_BUFFER_LIST NetBufferLists,
                                  NDIS_PORT_NUMBER PortNumber,
                                  ULONG SendFlags)
{
    OHF_ADAPTER *Adapter = (OHF_ADAPTER *)FilterModuleContext;
    ULONG ChainCount = 0;
    UINT64 Packets = 0;
    UINT64 Bytes = 0;

    if (NetBufferLists == NULL) {
        return;
    }

    OhfCountChain(NetBufferLists, &ChainCount, &Packets, &Bytes);
    InterlockedAdd(&Adapter->OutstandingSends, (LONG)ChainCount);

    if (OhfAtomicRead(&Adapter->State) == OHFILTER_STATE_RUNNING) {
        /* Se cuenta al ofrecer el tráfico a la capa inferior. Si el
         * miniport lo descarta después, el contador refleja tráfico
         * ofrecido, no confirmado; es la semántica documentada en
         * ohfilter_ioctl.h y suficiente para estadísticas. */
        InterlockedAdd64(&Adapter->TxPackets, (LONG64)Packets);
        InterlockedAdd64(&Adapter->TxBytes, (LONG64)Bytes);
        OhfCaptureChain(Adapter, NetBufferLists,
                        OHFILTER_CAPTURE_DIR_TX);
        NdisFSendNetBufferLists(Adapter->FilterHandle, NetBufferLists,
                                PortNumber, SendFlags);
    } else {
        PNET_BUFFER_LIST Nbl;
        ULONG CompleteFlags = 0;

        for (Nbl = NetBufferLists; Nbl != NULL;
             Nbl = NET_BUFFER_LIST_NEXT_NBL(Nbl)) {
            NET_BUFFER_LIST_STATUS(Nbl) = NDIS_STATUS_PAUSED;
        }
        if ((SendFlags & NDIS_SEND_FLAGS_DISPATCH_LEVEL) != 0) {
            CompleteFlags |= NDIS_SEND_COMPLETE_FLAGS_DISPATCH_LEVEL;
        }
        NdisFSendNetBufferListsComplete(Adapter->FilterHandle,
                                        NetBufferLists, CompleteFlags);
        InterlockedAdd(&Adapter->OutstandingSends, -(LONG)ChainCount);
        OhfMaybeCompletePause(Adapter);
    }
}

static VOID OhfSendNetBufferListsComplete(NDIS_HANDLE FilterModuleContext,
                                          PNET_BUFFER_LIST NetBufferLists,
                                          ULONG SendCompleteFlags)
{
    OHF_ADAPTER *Adapter = (OHF_ADAPTER *)FilterModuleContext;
    PNET_BUFFER_LIST ForeignHead = NULL;
    PNET_BUFFER_LIST *ForeignTail = &ForeignHead;
    ULONG ChainCount = 0;

    if (NetBufferLists == NULL) {
        return;
    }

    /* Separar propios de ajenos: la cadena puede mezclar envíos de
     * protocolo con inyecciones nuestras hacia abajo. Los ajenos se
     * completan hacia arriba tal cual (camino v0); los propios se
     * liberan aquí y nunca suben a los protocolos, que no los
     * originaron. */
    while (NetBufferLists != NULL) {
        PNET_BUFFER_LIST Nbl = NetBufferLists;
        NetBufferLists = NET_BUFFER_LIST_NEXT_NBL(Nbl);
        NET_BUFFER_LIST_NEXT_NBL(Nbl) = NULL;
        ChainCount++;

        if (OhfIsInjectedNbl(Adapter, Nbl)) {
            if (NET_BUFFER_LIST_STATUS(Nbl) != NDIS_STATUS_SUCCESS) {
                InterlockedIncrement64(&Adapter->InjectFailed);
            }
            OhfFreeInjectedNbl(Nbl);
        } else {
            *ForeignTail = Nbl;
            ForeignTail = &NET_BUFFER_LIST_NEXT_NBL(Nbl);
        }
    }

    /* Primero pasar hacia arriba, después descontar: si descontáramos
     * y completáramos un Pause antes de pasar la compleción, NDIS
     * podría avanzar a Detach mientras este handler aún usa el
     * contexto. */
    if (ForeignHead != NULL) {
        NdisFSendNetBufferListsComplete(Adapter->FilterHandle,
                                        ForeignHead, SendCompleteFlags);
    }
    InterlockedAdd(&Adapter->OutstandingSends, -(LONG)ChainCount);
    OhfMaybeCompletePause(Adapter);
}

static VOID OhfCancelSendNetBufferLists(NDIS_HANDLE FilterModuleContext,
                                        PVOID CancelId)
{
    OHF_ADAPTER *Adapter = (OHF_ADAPTER *)FilterModuleContext;

    /* No retenemos envíos: la cancelación siempre es de la capa
     * inferior. Se reenvía tal cual. */
    NdisFCancelSendNetBufferLists(Adapter->FilterHandle, CancelId);
}

static VOID OhfReceiveNetBufferLists(NDIS_HANDLE FilterModuleContext,
                                     PNET_BUFFER_LIST NetBufferLists,
                                     NDIS_PORT_NUMBER PortNumber,
                                     ULONG NumberOfNetBufferLists,
                                     ULONG ReceiveFlags)
{
    OHF_ADAPTER *Adapter = (OHF_ADAPTER *)FilterModuleContext;
    ULONG ChainCount = 0;
    UINT64 Packets = 0;
    UINT64 Bytes = 0;

    if (NetBufferLists == NULL) {
        return;
    }

    /* Contamos la cadena nosotros mismos para los pendientes (debe
     * coincidir con NumberOfNetBufferLists; si NDIS y la cadena
     * discreparan, manda la cadena, que es lo que Return nos
     * devolverá). NumberOfNetBufferLists se reenvía sin tocar. */
    OhfCountChain(NetBufferLists, &ChainCount, &Packets, &Bytes);
    InterlockedAdd(&Adapter->OutstandingReceives, (LONG)ChainCount);

    if (OhfAtomicRead(&Adapter->State) == OHFILTER_STATE_RUNNING) {
        OHF_CONSUME_SNAPSHOT Snap;

        InterlockedAdd64(&Adapter->RxPackets, (LONG64)Packets);
        InterlockedAdd64(&Adapter->RxBytes, (LONG64)Bytes);
        /* La copia de captura va primero e igual que siempre: el
         * servicio traduce desde la copia, tambien de lo consumido. */
        OhfCaptureChain(Adapter, NetBufferLists,
                        OHFILTER_CAPTURE_DIR_RX);

        if (!OhfConsumeSnapshotFor(Adapter, &Snap)) {
            /* Sin consumo (defecto): pass-through exacto de la 0.3. */
            NdisFIndicateReceiveNetBufferLists(Adapter->FilterHandle,
                                               NetBufferLists, PortNumber,
                                               NumberOfNetBufferLists,
                                               ReceiveFlags);
            /* RESOURCES (NDIS_TEST_RECEIVE_CANNOT_PEND): NDIS NO
             * llamara a nuestro FilterReturnNetBufferLists; la
             * propiedad de los NBLs volvio al retornar la indicacion.
             * Hay que descontar aqui los pendientes, o el contador se
             * fuga y el siguiente Pause nunca drena. Patron
             * TrackReceives del sample de Microsoft. Sin RESOURCES,
             * descuenta Return. */
            if (NDIS_TEST_RECEIVE_CANNOT_PEND(ReceiveFlags)) {
                InterlockedAdd(&Adapter->OutstandingReceives,
                               -(LONG)ChainCount);
                OhfMaybeCompletePause(Adapter);
            }
        } else {
            /* Consumo NAT: separar la cadena en los que pasan a la
             * pila y los que el NAT va a traducir (no se indican).
             * Contabilidad de pendientes: se sumo ChainCount al
             * entrar; los consumidos se descuentan aqui tras
             * devolverlos (o no indicarlos con RESOURCES), los que
             * pasan con RESOURCES tambien aqui, y los que pasan sin
             * RESOURCES los descuenta Return cuando vuelvan. */
            PNET_BUFFER_LIST PassHead = NULL;
            PNET_BUFFER_LIST *PassTail = &PassHead;
            PNET_BUFFER_LIST ConsumeHead = NULL;
            PNET_BUFFER_LIST *ConsumeTail = &ConsumeHead;
            ULONG PassCount = 0;
            ULONG ConsumeCount = 0;
            LONG HandledHere;

            while (NetBufferLists != NULL) {
                PNET_BUFFER_LIST Nbl = NetBufferLists;
                NetBufferLists = NET_BUFFER_LIST_NEXT_NBL(Nbl);
                NET_BUFFER_LIST_NEXT_NBL(Nbl) = NULL;
                if (OhfNblShouldConsume(Nbl, &Snap)) {
                    *ConsumeTail = Nbl;
                    ConsumeTail = &NET_BUFFER_LIST_NEXT_NBL(Nbl);
                    ConsumeCount++;
                } else {
                    *PassTail = Nbl;
                    PassTail = &NET_BUFFER_LIST_NEXT_NBL(Nbl);
                    PassCount++;
                }
            }

            if (ConsumeCount != 0) {
                if (Snap.IsDownstream) {
                    InterlockedAdd64(&g_Ohf.ConsumedClient,
                                     (LONG64)ConsumeCount);
                } else {
                    InterlockedAdd64(&g_Ohf.ConsumedUpstream,
                                     (LONG64)ConsumeCount);
                }
                /* Con RESOURCES esta prohibido devolver: la
                 * propiedad vuelve sola al retornar este handler y
                 * simplemente no indicarlos es el descarte correcto.
                 * Sin RESOURCES hay que devolverlos al miniport. */
                if (NDIS_TEST_RECEIVE_CAN_PEND(ReceiveFlags)) {
                    ULONG ReturnFlags = 0;
                    if ((ReceiveFlags &
                         NDIS_RECEIVE_FLAGS_DISPATCH_LEVEL) != 0) {
                        ReturnFlags |= NDIS_RETURN_FLAGS_DISPATCH_LEVEL;
                    }
                    NdisFReturnNetBufferLists(Adapter->FilterHandle,
                                              ConsumeHead, ReturnFlags);
                }
            }
            if (PassHead != NULL) {
                NdisFIndicateReceiveNetBufferLists(
                    Adapter->FilterHandle, PassHead, PortNumber,
                    PassCount, ReceiveFlags);
            }
            HandledHere = (LONG)ConsumeCount;
            if (NDIS_TEST_RECEIVE_CANNOT_PEND(ReceiveFlags)) {
                HandledHere += (LONG)PassCount;
            }
            if (HandledHere != 0) {
                InterlockedAdd(&Adapter->OutstandingReceives,
                               -HandledHere);
                OhfMaybeCompletePause(Adapter);
            }
        }
    } else {
        /* No Running (Pausing/Paused): descartamos devolviendo los
         * NBLs al miniport, SALVO con RESOURCES: en ese caso el
         * contrato NDIS prohíbe NdisFReturnNetBufferLists (la
         * propiedad vuelve sola al retornar este handler) y llamarlo
         * es una doble devolución que corrompe las listas del
         * miniport -> BSOD. Con RESOURCES: no tocar los NBLs, solo
         * descontar nuestro pendiente y retornar. */
        if (NDIS_TEST_RECEIVE_CAN_PEND(ReceiveFlags)) {
            ULONG ReturnFlags = 0;

            if ((ReceiveFlags & NDIS_RECEIVE_FLAGS_DISPATCH_LEVEL) != 0) {
                ReturnFlags |= NDIS_RETURN_FLAGS_DISPATCH_LEVEL;
            }
            NdisFReturnNetBufferLists(Adapter->FilterHandle,
                                      NetBufferLists, ReturnFlags);
        }
        InterlockedAdd(&Adapter->OutstandingReceives, -(LONG)ChainCount);
        OhfMaybeCompletePause(Adapter);
    }
}

static VOID OhfReturnNetBufferLists(NDIS_HANDLE FilterModuleContext,
                                    PNET_BUFFER_LIST NetBufferLists,
                                    ULONG ReturnFlags)
{
    OHF_ADAPTER *Adapter = (OHF_ADAPTER *)FilterModuleContext;
    PNET_BUFFER_LIST ForeignHead = NULL;
    PNET_BUFFER_LIST *ForeignTail = &ForeignHead;
    ULONG ChainCount = 0;

    if (NetBufferLists == NULL) {
        return;
    }

    /* Separar propios de ajenos, igual que en SendComplete: los
     * ajenos vuelven al miniport tal cual (camino v0); los propios
     * son indicaciones nuestras hacia arriba que los protocolos ya
     * soltaron, y se liberan aquí en vez de devolverlos a un
     * miniport que nunca los originó. */
    while (NetBufferLists != NULL) {
        PNET_BUFFER_LIST Nbl = NetBufferLists;
        NetBufferLists = NET_BUFFER_LIST_NEXT_NBL(Nbl);
        NET_BUFFER_LIST_NEXT_NBL(Nbl) = NULL;
        ChainCount++;

        if (OhfIsInjectedNbl(Adapter, Nbl)) {
            OhfFreeInjectedNbl(Nbl);
        } else {
            *ForeignTail = Nbl;
            ForeignTail = &NET_BUFFER_LIST_NEXT_NBL(Nbl);
        }
    }

    /* Mismo orden que en SendComplete: primero devolver hacia abajo,
     * después descontar y quizá completar el Pause. */
    if (ForeignHead != NULL) {
        NdisFReturnNetBufferLists(Adapter->FilterHandle, ForeignHead,
                                  ReturnFlags);
    }
    InterlockedAdd(&Adapter->OutstandingReceives, -(LONG)ChainCount);
    OhfMaybeCompletePause(Adapter);
}

/* ------------------------------------------------------------------ */
/* OID, estado y PnP: pass-through                                     */
/* ------------------------------------------------------------------ */

/* OID de protocolo: CLONAR siempre, nunca reenviar el original, y
 * hacerlo EXACTAMENTE como el boilerplate oficial ndislwf de
 * Microsoft (FilterOidRequest / FilterOidRequestComplete):
 *  - NdisAllocateCloneOidRequest con nuestro FilterHandle.
 *  - NO tocar Clone->RequestHandle: el clon conserva el handle del
 *    protocolo originador. Sobrescribirlo con el FilterHandle (lo
 *    que haciamos hasta el 2026-12-28) enruta mal la indicacion de
 *    estado cuando el miniport completa con
 *    NDIS_STATUS_INDICATION_REQUIRED, frecuente en OID Wi-Fi/DOT11:
 *    sospechoso principal del BSOD KMODE_EXCEPTION_NOT_HANDLED de
 *    min-oid en el Realtek USB de Leo.
 *  - Clone->RequestId = Original->RequestId (explicito, como el
 *    sample) para que la cancelacion por RequestId siga casando.
 *  - SourceReserved[0] = Original, sin contexto asignado ni lista
 *    de pendientes: el sample no los necesita.
 *  - CancelOidRequestHandler a NULL: NDIS cancela el clon
 *    automaticamente cuando el protocolo cancela el original.
 *  - Si NdisFOidRequest no devuelve PENDING, se completa por el
 *    mismo handler de complecion y se devuelve PENDING, igual que
 *    el sample; nunca se devuelve el estado final directamente.
 * No contamos OID pendientes para Pause: NDIS secuencia
 * pause/detach respecto a los OID de protocolo, igual que en el
 * sample oficial; los unicos OID que originamos nosotros (MAC)
 * estan protegidos por refcount. */
static VOID OhfOidCopyResult(PNDIS_OID_REQUEST Original,
                             PNDIS_OID_REQUEST Clone)
{
    /* SupportedRevision: en sets el filtro que completa debe
     * devolver la revision soportada que reporto el miniport. */
    Original->SupportedRevision = Clone->SupportedRevision;
    switch (Original->RequestType) {
    case NdisRequestQueryInformation:
    case NdisRequestQueryStatistics:
        Original->DATA.QUERY_INFORMATION.BytesWritten =
            Clone->DATA.QUERY_INFORMATION.BytesWritten;
        Original->DATA.QUERY_INFORMATION.BytesNeeded =
            Clone->DATA.QUERY_INFORMATION.BytesNeeded;
        break;
    case NdisRequestSetInformation:
        Original->DATA.SET_INFORMATION.BytesRead =
            Clone->DATA.SET_INFORMATION.BytesRead;
        Original->DATA.SET_INFORMATION.BytesNeeded =
            Clone->DATA.SET_INFORMATION.BytesNeeded;
        break;
    case NdisRequestMethod:
        Original->DATA.METHOD_INFORMATION.OutputBufferLength =
            Clone->DATA.METHOD_INFORMATION.OutputBufferLength;
        Original->DATA.METHOD_INFORMATION.BytesWritten =
            Clone->DATA.METHOD_INFORMATION.BytesWritten;
        Original->DATA.METHOD_INFORMATION.BytesRead =
            Clone->DATA.METHOD_INFORMATION.BytesRead;
        Original->DATA.METHOD_INFORMATION.BytesNeeded =
            Clone->DATA.METHOD_INFORMATION.BytesNeeded;
        break;
    default:
        break;
    }
}

static VOID OhfOidCompleteCommon(OHF_ADAPTER *Adapter,
                                 PNDIS_OID_REQUEST Clone,
                                 NDIS_STATUS Status, BOOLEAN Direct)
{
    PNDIS_OID_REQUEST Original;

    RtlCopyMemory(&Original, Clone->SourceReserved, sizeof(Original));

    OhfOidCopyResult(Original, Clone);
    NdisFreeCloneOidRequest(Adapter->FilterHandle, Clone);

    if (Direct) {
        NdisFDirectOidRequestComplete(Adapter->FilterHandle, Original,
                                      Status);
    } else {
        NdisFOidRequestComplete(Adapter->FilterHandle, Original, Status);
    }
}

static NDIS_STATUS OhfOidForward(OHF_ADAPTER *Adapter,
                                 PNDIS_OID_REQUEST OidRequest,
                                 BOOLEAN Direct)
{
    PNDIS_OID_REQUEST Clone = NULL;
    NDIS_STATUS Status;

    Status = NdisAllocateCloneOidRequest(Adapter->FilterHandle,
                                         OidRequest, OHF_POOL_TAG,
                                         &Clone);
    if (Status != NDIS_STATUS_SUCCESS) {
        return Status;
    }

    /* RequestHandle NO se toca (ver comentario de cabecera). */
    Clone->RequestId = OidRequest->RequestId;
    RtlCopyMemory(Clone->SourceReserved, &OidRequest,
                  sizeof(OidRequest));

    Status = Direct ? NdisFDirectOidRequest(Adapter->FilterHandle, Clone)
                    : NdisFOidRequest(Adapter->FilterHandle, Clone);
    if (Status != NDIS_STATUS_PENDING) {
        OhfOidCompleteCommon(Adapter, Clone, Status, Direct);
        Status = NDIS_STATUS_PENDING;
    }
    return Status;
}

static NDIS_STATUS OhfOidRequest(NDIS_HANDLE FilterModuleContext,
                                 PNDIS_OID_REQUEST OidRequest)
{
    return OhfOidForward((OHF_ADAPTER *)FilterModuleContext, OidRequest,
                         FALSE);
}

static VOID OhfOidRequestComplete(NDIS_HANDLE FilterModuleContext,
                                  PNDIS_OID_REQUEST OidRequest,
                                  NDIS_STATUS Status)
{
    OHF_ADAPTER *Adapter = (OHF_ADAPTER *)FilterModuleContext;

    /* ¿Es nuestra petición interna de MAC? Solo si el puntero
     * registrado coincide exactamente y ganamos el CAS que lo limpia. */
    if (InterlockedCompareExchangePointer(&Adapter->InternalOidRequest,
                                          NULL,
                                          OidRequest) == OidRequest) {
        OHF_MAC_QUERY *Query;
        ULONG BytesWritten;

        InterlockedExchangePointer(&Adapter->InternalOidRequestId,
                                   NULL);

        RtlCopyMemory(&Query, OidRequest->SourceReserved,
                      sizeof(Query));
        BytesWritten = OidRequest->DATA.QUERY_INFORMATION.BytesWritten;
        OhfMacQueryComplete(Query, Status, BytesWritten);
        return;
    }

    OhfOidCompleteCommon(Adapter, OidRequest, Status, FALSE);
}

/* OID directo (NDIS 6.30): mismo clonado. Nunca originamos OID
 * directos en la v0. */
static NDIS_STATUS OhfDirectOidRequest(NDIS_HANDLE FilterModuleContext,
                                       PNDIS_OID_REQUEST OidRequest)
{
    return OhfOidForward((OHF_ADAPTER *)FilterModuleContext, OidRequest,
                         TRUE);
}

static VOID OhfDirectOidRequestComplete(NDIS_HANDLE FilterModuleContext,
                                        PNDIS_OID_REQUEST OidRequest,
                                        NDIS_STATUS Status)
{
    OhfOidCompleteCommon((OHF_ADAPTER *)FilterModuleContext, OidRequest,
                         Status, TRUE);
}


/* Indicaciones de estado: actualizamos el enlace si es connect/
 * disconnect y siempre pasamos hacia arriba. Tragarse una indicación
 * rompería la detección de enlace de los protocolos. */
static VOID OhfStatus(NDIS_HANDLE FilterModuleContext,
                      PNDIS_STATUS_INDICATION StatusIndication)
{
    OHF_ADAPTER *Adapter = (OHF_ADAPTER *)FilterModuleContext;

    if (StatusIndication != NULL) {
        if (StatusIndication->StatusCode == NDIS_STATUS_MEDIA_CONNECT) {
            InterlockedExchange(&Adapter->LinkState,
                                OHFILTER_LINK_CONNECTED);
        } else if (StatusIndication->StatusCode ==
                   NDIS_STATUS_MEDIA_DISCONNECT) {
            InterlockedExchange(&Adapter->LinkState,
                                OHFILTER_LINK_DISCONNECTED);
        }
    }
    NdisFIndicateStatus(Adapter->FilterHandle, StatusIndication);
}

static VOID OhfDevicePnPEventNotify(NDIS_HANDLE FilterModuleContext,
                                    PNET_DEVICE_PNP_EVENT NetDevicePnPEvent)
{
    UNREFERENCED_PARAMETER(FilterModuleContext);
    UNREFERENCED_PARAMETER(NetDevicePnPEvent);
    /* Sin estado PnP propio que mantener en la v0. NDIS sigue
     * propagando el evento; este handler es solo notificación. */
}

static NDIS_STATUS OhfNetPnPEvent(NDIS_HANDLE FilterModuleContext,
                                  PNET_PNP_EVENT_NOTIFICATION NetPnPEventNotification)
{
    UNREFERENCED_PARAMETER(FilterModuleContext);
    UNREFERENCED_PARAMETER(NetPnPEventNotification);
    /* Devolver éxito: NDIS propaga el evento a los protocolos. */
    return NDIS_STATUS_SUCCESS;
}

/* ------------------------------------------------------------------ */
/* Consulta de MAC vía OID_802_3_CURRENT_ADDRESS                       */
/*                                                                     */
/* Se ejecuta en un work item (PASSIVE_LEVEL, fuera de cualquier      */
/* llamada NDIS) encolado desde Restart. El adaptador virtual Wi-Fi   */
/* Direct y los miniports Wi-Fi nativos se presentan como Ethernet    */
/* hacia NDIS, así que el OID 802.3 es el correcto para todos los     */
/* adaptadores a los que nos adjuntamos (FilterMediaTypes ethernet/   */
/* wlan en el INF). Si falla, MacValid queda a 0 y se reintenta en    */
/* el siguiente Restart; no es un error fatal para contar tráfico.    */
/* ------------------------------------------------------------------ */

static VOID OhfQueueMacQuery(OHF_ADAPTER *Adapter)
{
    OHF_MAC_WORK *Work;

    if (g_Ohf.ControlDevice == NULL) {
        return;
    }
    if (InterlockedExchange(&Adapter->MacQueryQueued, 1) != 0) {
        return; /* ya hay uno encolado o en curso */
    }

    Work = (OHF_MAC_WORK *)ExAllocatePool2(POOL_FLAG_NON_PAGED,
                                           sizeof(OHF_MAC_WORK),
                                           OHF_POOL_TAG);
    if (Work == NULL) {
        InterlockedExchange(&Adapter->MacQueryQueued, 0);
        return;
    }

    Work->WorkItem = IoAllocateWorkItem(g_Ohf.ControlDevice);
    if (Work->WorkItem == NULL) {
        ExFreePoolWithTag(Work, OHF_POOL_TAG);
        InterlockedExchange(&Adapter->MacQueryQueued, 0);
        return;
    }

    /* La referencia mantiene vivo el adaptador aunque llegue Detach
     * antes de que el work item se ejecute; Detach esperará en el
     * rundown. El dispositivo de control vive hasta después de
     * desregistrar el filtro en Unload, así que el work item siempre
     * tiene un device object válido. */
    Work->Adapter = Adapter;
    OhfReferenceAdapter(Adapter);
    IoQueueWorkItem(Work->WorkItem, OhfMacWorkRoutine,
                    DelayedWorkQueue, Work);
}

static VOID OhfMacWorkRoutine(PDEVICE_OBJECT DeviceObject, PVOID Context)
{
    OHF_MAC_WORK *Work = (OHF_MAC_WORK *)Context;
    OHF_ADAPTER *Adapter = Work->Adapter;
    PIO_WORKITEM WorkItem = Work->WorkItem;

    UNREFERENCED_PARAMETER(DeviceObject);

    /* Solo consultar si seguimos Running: en Paused/Detaching el OID
     * fallaría o, peor, llegaría a un módulo en desmontaje. La
     * referencia que traemos impide que Detach libere el contexto,
     * pero no hace válido emitir OID fuera de Running. Queda una
     * ventana pequeña (Running al comprobar, Pause justo después):
     * NdisFOidRequest devolverá error o completará, y ambos caminos
     * están manejados con refcount. */
    if (OhfAtomicRead(&Adapter->MacValid) == 0 &&
        OhfAtomicRead(&Adapter->State) == OHFILTER_STATE_RUNNING) {
        OhfQueryMacAddress(Adapter);
    }

    InterlockedExchange(&Adapter->MacQueryQueued, 0);
    IoFreeWorkItem(WorkItem);
    ExFreePoolWithTag(Work, OHF_POOL_TAG);
    OhfDereferenceAdapter(Adapter);
}

static VOID OhfQueryMacAddress(OHF_ADAPTER *Adapter)
{
    OHF_MAC_QUERY *Query;
    NDIS_STATUS Status;
    LARGE_INTEGER Timeout;

    Query = (OHF_MAC_QUERY *)ExAllocatePool2(POOL_FLAG_NON_PAGED,
                                             sizeof(OHF_MAC_QUERY),
                                             OHF_POOL_TAG);
    if (Query == NULL) {
        return;
    }

    Query->Adapter = Adapter;
    Query->RefCount = 2; /* emisor + compleción */
    KeInitializeEvent(&Query->Event, NotificationEvent, FALSE);
    OhfReferenceAdapter(Adapter); /* la suelta el último deref */

    /* No existe NdisAllocateOidRequest en el WDK: un filtro que
     * origina un OID asigna el NDIS_OID_REQUEST de su propio pool
     * (no paginado, a cero) y lo inicializa según la documentación
     * de NDIS_OID_REQUEST / NdisFOidRequest; NdisAllocateCloneOidRequest
     * es solo para clonar peticiones de protocolo. Header.Size es el
     * tamaño de la revision 1, no sizeof completo (con NDIS 6.30 la
     * estructura no incluye los campos de la revision 2). */
    Query->Request = (PNDIS_OID_REQUEST)ExAllocatePool2(
        POOL_FLAG_NON_PAGED, sizeof(NDIS_OID_REQUEST), OHF_POOL_TAG);
    if (Query->Request == NULL) {
        OhfDereferenceAdapter(Adapter);
        ExFreePoolWithTag(Query, OHF_POOL_TAG);
        return;
    }

    Query->Request->Header.Type = NDIS_OBJECT_TYPE_OID_REQUEST;
    Query->Request->Header.Revision = NDIS_OID_REQUEST_REVISION_1;
    Query->Request->Header.Size = NDIS_SIZEOF_OID_REQUEST_REVISION_1;
    Query->Request->RequestType = NdisRequestQueryInformation;
    Query->Request->PortNumber = 0;
    /* RequestHandle identifica al originador: dejarlo NULL es
     * pedir que un miniport/NDIS lo desreferencie (sospechoso
     * BSOD KMODE corrección 11). Timeout en segundos para NDIS. */
    Query->Request->RequestHandle = Adapter->FilterHandle;
    Query->Request->Timeout = 5;
    /* RequestId único (el propio contexto) por si alguna vez hay que
     * cancelar; SourceReserved es nuestro como originadores y guarda
     * el contexto para el handler de compleción. */
    Query->Request->RequestId = Query;
    RtlCopyMemory(Query->Request->SourceReserved, &Query,
                  sizeof(Query));
    Query->Request->DATA.QUERY_INFORMATION.Oid =
        OID_802_3_CURRENT_ADDRESS;
    Query->Request->DATA.QUERY_INFORMATION.InformationBuffer =
        Query->Buffer;
    Query->Request->DATA.QUERY_INFORMATION.InformationBufferLength =
        sizeof(Query->Buffer);
    Query->Request->DATA.QUERY_INFORMATION.BytesWritten = 0;
    Query->Request->DATA.QUERY_INFORMATION.BytesNeeded = 0;

    /* Registrar antes de emitir. Si ya hay una petición interna en
     * vuelo (p. ej. una abandonada por timeout que el miniport aún
     * no completó), no pisamos su puntero: se abandona este intento
     * y se reintentará en el próximo Restart. */
    if (InterlockedCompareExchangePointer(&Adapter->InternalOidRequest,
                                          Query->Request,
                                          NULL) != NULL) {
        ExFreePoolWithTag(Query->Request, OHF_POOL_TAG); /* pool propio, ver OhfQueryMacAddress */
        OhfDereferenceAdapter(Adapter);
        ExFreePoolWithTag(Query, OHF_POOL_TAG);
        return;
    }
    InterlockedExchangePointer(&Adapter->InternalOidRequestId, Query);

    Status = NdisFOidRequest(Adapter->FilterHandle, Query->Request);
    if (Status != NDIS_STATUS_PENDING) {
        /* Compleción síncrona: el handler NO será llamado. Reclamar
         * el puntero registrado y completar nosotros mismos. Si el
         * CAS falla, el handler ya lo procesó (no debería ocurrir
         * según el contrato NDIS); en ese caso esperamos el evento
         * como en la ruta asíncrona. */
        if (InterlockedCompareExchangePointer(
                &Adapter->InternalOidRequest, NULL, Query->Request) ==
            Query->Request) {
            InterlockedExchangePointer(&Adapter->InternalOidRequestId,
                                       NULL);
            OhfMacQueryComplete(
                Query, Status,
                Query->Request->DATA.QUERY_INFORMATION.BytesWritten);
            OhfMacQueryDereference(Query); /* referencia del emisor */
            return;
        }
    }

    Timeout.QuadPart = OHF_MAC_OID_TIMEOUT_100NS;
    Status = KeWaitForSingleObject(&Query->Event, Executive, KernelMode,
                                   FALSE, &Timeout);
    if (Status == STATUS_TIMEOUT) {
        /* Cancelar la petición en vez de abandonarla en vuelo
         * (B-06): NdisFCancelOidRequest pide a NDIS/miniport que la
         * completen ya (con error), y esperamos otro plazo a que
         * la compleción señalice. El RequestId es Query, que sigue
         * vivo por nuestra referencia de emisor. Si aun así no
         * completa, abandonamos la espera, no la petición: el
         * contexto y la referencia al adaptador siguen vivos en
         * manos de la compleción, y Detach cancelará de nuevo y
         * esperará ese rundown. */
        OHF_TRACE("timeout OID MAC en %ws; cancelando la peticion\n",
                  Adapter->InstanceName);
        NdisFCancelOidRequest(Adapter->FilterHandle, Query);
        Timeout.QuadPart = OHF_MAC_OID_TIMEOUT_100NS;
        Status = KeWaitForSingleObject(&Query->Event, Executive,
                                       KernelMode, FALSE, &Timeout);
        if (Status == STATUS_TIMEOUT) {
            OHF_TRACE("OID MAC en %ws sin completar tras cancelar; "
                      "la complecion tardia liberara el contexto\n",
                      Adapter->InstanceName);
        }
    }
    OhfMacQueryDereference(Query); /* referencia del emisor */
}

/* Compleción de la consulta de MAC, llamada exactamente una vez:
 * desde OhfOidRequestComplete (ruta asíncrona) o desde el emisor
 * (ruta síncrona). Libera el NDIS_OID_REQUEST aquí, en el lado de la
 * compleción, para que nadie lo libere mientras NDIS aún está dentro
 * de la llamada de compleción. Después de soltar la referencia de
 * compleción no se toca Query: el emisor podría ser el último y
 * liberarlo concurrentemente. */
static VOID OhfMacQueryComplete(OHF_MAC_QUERY *Query,
                                NDIS_STATUS Status,
                                ULONG BytesWritten)
{
    OHF_ADAPTER *Adapter = Query->Adapter;

    if (Status == NDIS_STATUS_SUCCESS &&
        BytesWritten >= sizeof(Adapter->MacAddress)) {
        /* Escribir la MAC y solo después publicar MacValid con una
         * operación interlocked (barrera): quien lea MacValid==1 con
         * lectura atómica verá la MAC completa. Una vez válida nunca
         * se reescribe, así que no hay lecturas rasgadas. */
        RtlCopyMemory(Adapter->MacAddress, Query->Buffer,
                      sizeof(Adapter->MacAddress));
        InterlockedExchange(&Adapter->MacValid, 1);
        OHF_TRACE("MAC %ws = %02x-%02x-%02x-%02x-%02x-%02x\n",
                  Adapter->InstanceName,
                  Adapter->MacAddress[0], Adapter->MacAddress[1],
                  Adapter->MacAddress[2], Adapter->MacAddress[3],
                  Adapter->MacAddress[4], Adapter->MacAddress[5]);
    } else {
        OHF_TRACE("OID MAC fallo en %ws status=0x%08x bytes=%u\n",
                  Adapter->InstanceName, Status, BytesWritten);
    }

    ExFreePoolWithTag(Query->Request, OHF_POOL_TAG); /* pool propio, ver OhfQueryMacAddress */
    Query->Request = NULL;
    KeSetEvent(&Query->Event, IO_NO_INCREMENT, FALSE);
    OhfMacQueryDereference(Query); /* referencia de la compleción */
}

static VOID OhfMacQueryDereference(OHF_MAC_QUERY *Query)
{
    if (InterlockedDecrement(&Query->RefCount) == 0) {
        OHF_ADAPTER *Adapter = Query->Adapter;
        ExFreePoolWithTag(Query, OHF_POOL_TAG);
        OhfDereferenceAdapter(Adapter);
    }
}

/* ------------------------------------------------------------------ */
/* Dispositivo de control e IOCTLs                                     */
/*                                                                     */
/* Todos los IOCTL son METHOD_BUFFERED y se completan síncronamente   */
/* en el dispatch: nunca se penden, así que no hay rutina de          */
/* cancelación que registrar (un cancel del llamante no tiene nada    */
/* que cancelar una vez dentro; el handler solo copia memoria bajo    */
/* spinlock breve o fuera de él con referencias tomadas).             */
/*                                                                     */
/* Validación paranoica: tamaños de entrada/salida exactos por IOCTL, */
/* Size y Version de la cabecera exactos, código desconocido          */
/* rechazado. El buffer del sistema lo asigna el I/O manager; nunca   */
/* se desreferencia memoria de user-mode.                             */
/* ------------------------------------------------------------------ */

static NTSTATUS OhfDispatchCreateClose(PDEVICE_OBJECT DeviceObject, PIRP Irp)
{
    PIO_STACK_LOCATION Stack = IoGetCurrentIrpStackLocation(Irp);

    UNREFERENCED_PARAMETER(DeviceObject);

    /* La ACL del dispositivo ya limita a SYSTEM/administradores.
     * Contamos handles abiertos solo para diagnóstico en Unload: el
     * servicio debe cerrar su handle antes de parar el driver. */
    if (Stack->MajorFunction == IRP_MJ_CREATE) {
        InterlockedIncrement(&g_Ohf.OpenHandleCount);
    } else if (Stack->MajorFunction == IRP_MJ_CLOSE) {
        if (InterlockedDecrement(&g_Ohf.OpenHandleCount) == 0) {
            /* Fail-open: si el proceso que capturaba/consumia muere
             * (o ohfilterctl se cierra sin apagar), el consumo se
             * apaga primero y la captura despues: el trafico vuelve
             * a pass-through exacto sin copias ni descartes.
             * IRP_MJ_CLOSE llega a PASSIVE_LEVEL: liberar es legal. */
            OhfConsumeDisable();
            OhfCaptureDisableAndFree();
        }
    }

    Irp->IoStatus.Status = STATUS_SUCCESS;
    Irp->IoStatus.Information = 0;
    IoCompleteRequest(Irp, IO_NO_INCREMENT);
    return STATUS_SUCCESS;
}

/* Valida la cabecera común. Devuelve TRUE si InputLength es exacto y
 * Size/Version coinciden con el protocolo. Solo se lee SystemBuffer
 * tras comprobar que el tamaño declarado por el I/O manager alcanza. */
static BOOLEAN OhfValidateRequest(PVOID SystemBuffer, ULONG InputLength)
{
    const OHFILTER_REQUEST *Request =
        (const OHFILTER_REQUEST *)SystemBuffer;

    if (SystemBuffer == NULL || InputLength != sizeof(OHFILTER_REQUEST)) {
        return FALSE;
    }
    if (Request->Size != sizeof(OHFILTER_REQUEST) ||
        Request->Version != OHFILTER_PROTOCOL_VERSION) {
        return FALSE;
    }
    return TRUE;
}

static NTSTATUS OhfIoctlGetVersion(PVOID SystemBuffer,
                                   ULONG InputLength,
                                   ULONG OutputLength,
                                   ULONG_PTR *Information)
{
    OHFILTER_VERSION_INFO *Info = (OHFILTER_VERSION_INFO *)SystemBuffer;

    if (!OhfValidateRequest(SystemBuffer, InputLength) ||
        OutputLength != sizeof(OHFILTER_VERSION_INFO)) {
        return STATUS_INVALID_PARAMETER;
    }

    RtlZeroMemory(Info, sizeof(*Info));
    Info->Size = sizeof(OHFILTER_VERSION_INFO);
    Info->Version = OHFILTER_PROTOCOL_VERSION;
    Info->DriverMajor = OHFILTER_DRIVER_MAJOR;
    Info->DriverMinor = OHFILTER_DRIVER_MINOR;
    Info->MaxAdapters = OHFILTER_MAX_ADAPTERS;
    Info->Features = OHFILTER_FEATURE_CAPTURE | OHFILTER_FEATURE_INJECT |
                     OHFILTER_FEATURE_CONSUME;
    *Information = sizeof(OHFILTER_VERSION_INFO);
    return STATUS_SUCCESS;
}

static NTSTATUS OhfIoctlGetCounters(PVOID SystemBuffer,
                                    ULONG InputLength,
                                    ULONG OutputLength,
                                    ULONG_PTR *Information)
{
    OHFILTER_COUNTERS *Counters = (OHFILTER_COUNTERS *)SystemBuffer;
    OHF_ADAPTER *Snapshot[OHFILTER_MAX_ADAPTERS];
    ULONG SnapshotCount = 0;
    ULONG TotalAdapters = 0;
    ULONG i;
    PLIST_ENTRY Entry;
    KIRQL OldIrql;

    if (!OhfValidateRequest(SystemBuffer, InputLength) ||
        OutputLength != sizeof(OHFILTER_COUNTERS)) {
        return STATUS_INVALID_PARAMETER;
    }

    /* Foto de punteros bajo spinlock, tomando una referencia por
     * adaptador. Fuera del lock copiamos con calma a PASSIVE_LEVEL:
     * si un Detach llega mientras tanto, retirará el adaptador de la
     * lista y esperará nuestro rundown antes de liberar, así que la
     * copia es segura y el spinlock se retiene microsegundos. */
    KeAcquireSpinLock(&g_Ohf.AdapterListLock, &OldIrql);
    for (Entry = g_Ohf.AdapterList.Flink;
         Entry != &g_Ohf.AdapterList;
         Entry = Entry->Flink) {
        TotalAdapters++;
        if (SnapshotCount < OHFILTER_MAX_ADAPTERS) {
            OHF_ADAPTER *Adapter =
                CONTAINING_RECORD(Entry, OHF_ADAPTER, Link);
            OhfReferenceAdapter(Adapter);
            Snapshot[SnapshotCount++] = Adapter;
        }
    }
    KeReleaseSpinLock(&g_Ohf.AdapterListLock, OldIrql);

    RtlZeroMemory(Counters, sizeof(*Counters));
    Counters->Size = sizeof(OHFILTER_COUNTERS);
    Counters->Version = OHFILTER_PROTOCOL_VERSION;
    Counters->AdapterCount = SnapshotCount;
    Counters->TotalAdapters = TotalAdapters;
    if (TotalAdapters > SnapshotCount) {
        Counters->Flags |= OHFILTER_COUNTERS_FLAG_TRUNCATED;
    }

    for (i = 0; i < SnapshotCount; i++) {
        OHF_ADAPTER *Adapter = Snapshot[i];
        OHFILTER_ADAPTER_COUNTERS *Out = &Counters->Adapters[i];

        /* Nombre/identidad: inmutables desde Attach. Contadores y
         * estado: lecturas atómicas. MAC: solo si MacValid, con el
         * orden de publicación descrito en OhfMacQueryComplete. La
         * foto no es transaccional entre adaptadores ni entre
         * contadores del mismo adaptador; para estadísticas es
         * suficiente y está documentado. */
        RtlCopyMemory(Out->Name, Adapter->Name, sizeof(Out->Name));
        RtlCopyMemory(Out->InstanceName, Adapter->InstanceName,
                      sizeof(Out->InstanceName));
        Out->NetLuid = Adapter->NetLuid;
        Out->IfIndex = Adapter->IfIndex;
        Out->MediaType = Adapter->MediaType;
        Out->PhysicalMediaType = Adapter->PhysicalMediaType;
        Out->State = (UINT32)OhfAtomicRead(&Adapter->State);
        Out->LinkState = (UINT32)OhfAtomicRead(&Adapter->LinkState);
        Out->TxPackets = OhfAtomicRead64(&Adapter->TxPackets);
        Out->TxBytes = OhfAtomicRead64(&Adapter->TxBytes);
        Out->RxPackets = OhfAtomicRead64(&Adapter->RxPackets);
        Out->RxBytes = OhfAtomicRead64(&Adapter->RxBytes);
        if (OhfAtomicRead(&Adapter->MacValid) != 0) {
            RtlCopyMemory(Out->MacAddress, Adapter->MacAddress,
                          sizeof(Out->MacAddress));
            Out->MacValid = 1;
        }

        OhfDereferenceAdapter(Adapter);
    }

    *Information = sizeof(OHFILTER_COUNTERS);
    return STATUS_SUCCESS;
}

static NTSTATUS OhfIoctlResetCounters(PVOID SystemBuffer,
                                      ULONG InputLength,
                                      ULONG OutputLength,
                                      ULONG_PTR *Information)
{
    PLIST_ENTRY Entry;
    KIRQL OldIrql;

    if (!OhfValidateRequest(SystemBuffer, InputLength) ||
        OutputLength != 0) {
        return STATUS_INVALID_PARAMETER;
    }

    /* Reset de todos los adaptadores bajo el spinlock de la lista:
     * mientras un adaptador está en la lista, su referencia de módulo
     * lo mantiene vivo, así que no hacen falta referencias extra. Un
     * incremento concurrente de la ruta de datos puede caer justo
     * antes o después del reset; no es transaccional y no importa
     * para contadores estadísticos. */
    KeAcquireSpinLock(&g_Ohf.AdapterListLock, &OldIrql);
    for (Entry = g_Ohf.AdapterList.Flink;
         Entry != &g_Ohf.AdapterList;
         Entry = Entry->Flink) {
        OHF_ADAPTER *Adapter =
            CONTAINING_RECORD(Entry, OHF_ADAPTER, Link);
        InterlockedExchange64(&Adapter->TxPackets, 0);
        InterlockedExchange64(&Adapter->TxBytes, 0);
        InterlockedExchange64(&Adapter->RxPackets, 0);
        InterlockedExchange64(&Adapter->RxBytes, 0);
    }
    KeReleaseSpinLock(&g_Ohf.AdapterListLock, OldIrql);

    *Information = 0;
    return STATUS_SUCCESS;
}

/* Rellena la cabecera de estado de captura. Llamar con CaptureLock
 * tomado: estadísticas, cola y Enabled se leen de forma consistente. */
static VOID OhfCaptureFillStatus(OHFILTER_CAPTURE_STATUS *Status)
{
    RtlZeroMemory(Status, sizeof(*Status));
    Status->Size = sizeof(OHFILTER_CAPTURE_STATUS);
    Status->Version = OHFILTER_PROTOCOL_VERSION;
    Status->Enabled =
        (OhfAtomicRead(&g_Ohf.CaptureEnabled) != 0) ? 1u : 0u;
    Status->Queued = (g_Ohf.CaptureQueue != NULL)
        ? g_Ohf.CaptureQueue->Count : 0u;
    Status->Capacity = OHFILTER_CAPTURE_CAPACITY;
    Status->Captured = g_Ohf.CaptureCaptured;
    Status->Dropped = g_Ohf.CaptureDropped;
    Status->Truncated = g_Ohf.CaptureTruncated;
}

static NTSTATUS OhfIoctlSetCapture(PVOID SystemBuffer,
                                   ULONG InputLength,
                                   ULONG OutputLength,
                                   ULONG_PTR *Information)
{
    OHFILTER_CAPTURE_CONFIG Config;
    OHFILTER_CAPTURE_STATUS *Status =
        (OHFILTER_CAPTURE_STATUS *)SystemBuffer;
    KIRQL OldIrql;

    if (SystemBuffer == NULL ||
        InputLength != sizeof(OHFILTER_CAPTURE_CONFIG) ||
        OutputLength != sizeof(OHFILTER_CAPTURE_STATUS)) {
        return STATUS_INVALID_PARAMETER;
    }
    /* Copia local antes de pisar el SystemBuffer con la salida
     * (METHOD_BUFFERED comparte buffer entrada/salida). */
    RtlCopyMemory(&Config, SystemBuffer, sizeof(Config));
    if (Config.Size != sizeof(OHFILTER_CAPTURE_CONFIG) ||
        Config.Version != OHFILTER_PROTOCOL_VERSION ||
        Config.Enabled > 1 || Config.Flags != 0 ||
        Config.Reserved != 0 || Config.Reserved1 != 0) {
        return STATUS_INVALID_PARAMETER;
    }

    if (Config.Enabled != 0) {
        /* Asignar fuera del lock a PASSIVE_LEVEL. Si ya estaba
         * encendida, la cola nueva sobra y se libera; la existente
         * (y su contenido) se conserva. Si la asignación falla, la
         * captura sigue apagada: fail-open, nunca a medias. */
        OHF_CAPTURE_QUEUE *Queue = (OHF_CAPTURE_QUEUE *)ExAllocatePool2(
            POOL_FLAG_NON_PAGED, sizeof(OHF_CAPTURE_QUEUE),
            OHF_POOL_TAG);
        BOOLEAN AlreadyOn;

        if (Queue == NULL) {
            return STATUS_INSUFFICIENT_RESOURCES;
        }
        KeAcquireSpinLock(&g_Ohf.CaptureLock, &OldIrql);
        AlreadyOn = (g_Ohf.CaptureQueue != NULL);
        if (!AlreadyOn) {
            g_Ohf.CaptureQueue = Queue;
            InterlockedExchange(&g_Ohf.CaptureEnabled, 1);
        }
        OhfCaptureFillStatus(Status);
        KeReleaseSpinLock(&g_Ohf.CaptureLock, OldIrql);
        if (AlreadyOn) {
            ExFreePoolWithTag(Queue, OHF_POOL_TAG);
        }
        OHF_TRACE("captura encendida (cola %u huecos de %u bytes)\n",
                  OHFILTER_CAPTURE_CAPACITY,
                  OHFILTER_CAPTURE_MAX_FRAME);
    } else {
        OhfCaptureDisableAndFree();
        KeAcquireSpinLock(&g_Ohf.CaptureLock, &OldIrql);
        OhfCaptureFillStatus(Status);
        KeReleaseSpinLock(&g_Ohf.CaptureLock, OldIrql);
        OHF_TRACE("captura apagada\n");
    }

    *Information = sizeof(OHFILTER_CAPTURE_STATUS);
    return STATUS_SUCCESS;
}

static NTSTATUS OhfIoctlReadCapture(PVOID SystemBuffer,
                                    ULONG InputLength,
                                    ULONG OutputLength,
                                    ULONG_PTR *Information)
{
    OHFILTER_CAPTURE_STATUS *Status =
        (OHFILTER_CAPTURE_STATUS *)SystemBuffer;
    UCHAR *Out;
    ULONG Remaining;
    KIRQL OldIrql;

    if (!OhfValidateRequest(SystemBuffer, InputLength)) {
        return STATUS_INVALID_PARAMETER;
    }
    if (OutputLength > OHFILTER_CAPTURE_MAX_READ) {
        return STATUS_INVALID_PARAMETER;
    }
    /* Exigir sitio para la cabecera y el registro más grande
     * posible: así toda llamada con cola no vacía progresa y ningún
     * registro se parte entre llamadas. */
    if (OutputLength < sizeof(OHFILTER_CAPTURE_STATUS) +
                           sizeof(OHFILTER_CAPTURE_RECORD) +
                           OHFILTER_CAPTURE_MAX_FRAME) {
        return STATUS_BUFFER_TOO_SMALL;
    }

    /* Drenar copiando al SystemBuffer (memoria del I/O manager, no
     * de user-mode) en lotes acotados, soltando el spinlock entre
     * lote y lote: copiar hasta 1 MiB con el lock global tomado
     * dejaba la ruta de datos esperando a DISPATCH_LEVEL durante
     * milisegundos (auditoría externa 2026-12-28, M-13). Cada lote
     * copia como mucho OHF_CAPTURE_READ_BATCH bytes (y siempre al
     * menos un registro, para progresar); entre lotes la captura
     * puede apagarse/liberarse o entrar tráfico nuevo, y todo se
     * re-comprueba al retomar el lock. Los registros se retiran de
     * la cola solo al copiarlos bajo el lock, así ninguno se pierde
     * ni se duplica aunque otro lector compita. */
    Out = (UCHAR *)SystemBuffer + sizeof(OHFILTER_CAPTURE_STATUS);
    Remaining = OutputLength - sizeof(OHFILTER_CAPTURE_STATUS);

    KeAcquireSpinLock(&g_Ohf.CaptureLock, &OldIrql);
    OhfCaptureFillStatus(Status);
    KeReleaseSpinLock(&g_Ohf.CaptureLock, OldIrql);

    for (;;) {
        ULONG BatchBytes = 0;
        BOOLEAN Done = FALSE;

        KeAcquireSpinLock(&g_Ohf.CaptureLock, &OldIrql);
        while (g_Ohf.CaptureQueue != NULL &&
               g_Ohf.CaptureQueue->Count != 0) {
            OHF_CAPTURE_QUEUE *Queue = g_Ohf.CaptureQueue;
            OHF_CAPTURE_SLOT *Slot = &Queue->Slots[Queue->Head];
            ULONG RecordSize = Slot->Header.RecordSize;

            if (RecordSize > Remaining) {
                Done = TRUE;
                break;
            }
            if (BatchBytes != 0 &&
                BatchBytes + RecordSize > OHF_CAPTURE_READ_BATCH) {
                break; /* soltar el lock y seguir en el próximo lote */
            }
            RtlCopyMemory(Out, &Slot->Header,
                          sizeof(OHFILTER_CAPTURE_RECORD));
            if (Slot->Header.CapturedLength != 0) {
                RtlCopyMemory(Out + sizeof(OHFILTER_CAPTURE_RECORD),
                              Slot->Data, Slot->Header.CapturedLength);
            }
            Out += RecordSize;
            Remaining -= RecordSize;
            BatchBytes += RecordSize;
            Status->PacketCount++;
            Queue->Head = (Queue->Head + 1) % OHFILTER_CAPTURE_CAPACITY;
            Queue->Count--;
        }
        if (g_Ohf.CaptureQueue == NULL ||
            g_Ohf.CaptureQueue->Count == 0) {
            Done = TRUE;
        }
        Status->Queued = (g_Ohf.CaptureQueue != NULL)
            ? g_Ohf.CaptureQueue->Count : 0u;
        KeReleaseSpinLock(&g_Ohf.CaptureLock, OldIrql);

        if (Done || BatchBytes == 0) {
            break;
        }
        /* Soltar el lock entre lotes ya deja entrar a la ruta de
         * datos (que espera a DISPATCH_LEVEL); no hace falta ceder
         * el procesador ni dormir, que añadiría latencia al drenaje
         * del NAT. */
    }

    Status->BytesUsed = OutputLength - Remaining;
    *Information = Status->BytesUsed;
    return STATUS_SUCCESS;
}


/* ¿Sigue este adaptador en la lista global? El llamante debe traer
 * una referencia tomada (la memoria no se libera mientras tanto);
 * Detach lo retira de la lista antes de soltar su referencia. */
static BOOLEAN OhfAdapterStillListed(OHF_ADAPTER *Adapter)
{
    PLIST_ENTRY Entry;
    BOOLEAN Found = FALSE;
    KIRQL OldIrql;

    KeAcquireSpinLock(&g_Ohf.AdapterListLock, &OldIrql);
    for (Entry = g_Ohf.AdapterList.Flink;
         Entry != &g_Ohf.AdapterList;
         Entry = Entry->Flink) {
        if (CONTAINING_RECORD(Entry, OHF_ADAPTER, Link) == Adapter) {
            Found = TRUE;
            break;
        }
    }
    KeReleaseSpinLock(&g_Ohf.AdapterListLock, OldIrql);
    return Found;
}

/* Busca un adaptador por IfIndex y/o NetLuid y devuelve una
 * referencia tomada, o NULL si no existe. Al menos uno de los dos
 * debe ser distinto de cero (validado por el llamante); si van los
 * dos, deben casar con el mismo adaptador. */
static OHF_ADAPTER *OhfFindAdapter(UINT32 IfIndex, UINT64 NetLuid)
{
    OHF_ADAPTER *Found = NULL;
    PLIST_ENTRY Entry;
    KIRQL OldIrql;

    KeAcquireSpinLock(&g_Ohf.AdapterListLock, &OldIrql);
    for (Entry = g_Ohf.AdapterList.Flink;
         Entry != &g_Ohf.AdapterList;
         Entry = Entry->Flink) {
        OHF_ADAPTER *Adapter =
            CONTAINING_RECORD(Entry, OHF_ADAPTER, Link);
        if ((IfIndex == 0 || Adapter->IfIndex == IfIndex) &&
            (NetLuid == 0 || Adapter->NetLuid == NetLuid)) {
            OhfReferenceAdapter(Adapter);
            Found = Adapter;
            break;
        }
    }
    KeReleaseSpinLock(&g_Ohf.AdapterListLock, OldIrql);
    return Found;
}

/* IOCTL INJECT: una trama por llamada. Validación completa antes de
 * tocar NDIS; la trama se copia a memoria propia y el NBL se entrega
 * a NDIS una sola vez. Tras entregarlo no se toca ni el NBL ni su
 * contexto: la compleción (SendComplete hacia abajo, Return hacia
 * arriba) puede haberlos liberado ya en otro hilo, o incluso de
 * forma síncrona reentrante en esta misma llamada. */
static NTSTATUS OhfIoctlInject(PVOID SystemBuffer,
                               ULONG InputLength,
                               ULONG OutputLength,
                               ULONG_PTR *Information)
{
    OHFILTER_INJECT_REQUEST Request;
    OHFILTER_INJECT_STATUS *Status =
        (OHFILTER_INJECT_STATUS *)SystemBuffer;
    OHF_ADAPTER *Adapter;
    OHF_INJECT_CONTEXT *Context = NULL;
    PNET_BUFFER_LIST Nbl = NULL;
    NDIS_HANDLE Pool;
    BOOLEAN Down;

    if (SystemBuffer == NULL ||
        OutputLength != sizeof(OHFILTER_INJECT_STATUS) ||
        InputLength < sizeof(OHFILTER_INJECT_REQUEST) +
                          OHFILTER_INJECT_MIN_FRAME ||
        InputLength > sizeof(OHFILTER_INJECT_REQUEST) +
                          OHFILTER_INJECT_MAX_FRAME) {
        return STATUS_INVALID_PARAMETER;
    }
    /* Copia local de la cabecera antes de pisar el SystemBuffer con
     * la salida (METHOD_BUFFERED comparte buffer entrada/salida);
     * la trama se copia a memoria propia más abajo, antes de
     * escribir la salida. */
    RtlCopyMemory(&Request, SystemBuffer, sizeof(Request));
    if (Request.Size != InputLength ||
        Request.Version != OHFILTER_PROTOCOL_VERSION ||
        (Request.Direction != OHFILTER_INJECT_DIR_DOWN &&
         Request.Direction != OHFILTER_INJECT_DIR_UP) ||
        Request.FrameLength < OHFILTER_INJECT_MIN_FRAME ||
        Request.FrameLength > OHFILTER_INJECT_MAX_FRAME ||
        Request.FrameLength !=
            InputLength - sizeof(OHFILTER_INJECT_REQUEST) ||
        (Request.IfIndex == 0 && Request.NetLuid == 0) ||
        Request.Flags != 0 || Request.Reserved != 0 ||
        Request.Reserved1 != 0) {
        return STATUS_INVALID_PARAMETER;
    }
    Down = (Request.Direction == OHFILTER_INJECT_DIR_DOWN);

    Adapter = OhfFindAdapter(Request.IfIndex, Request.NetLuid);
    if (Adapter == NULL) {
        return STATUS_NOT_FOUND;
    }

    Pool = OhfInjectEnsurePool(Adapter);
    Context = (OHF_INJECT_CONTEXT *)ExAllocatePool2(
        POOL_FLAG_NON_PAGED, sizeof(OHF_INJECT_CONTEXT), OHF_POOL_TAG);
    if (Pool == NULL || Context == NULL) {
        goto FailResources;
    }
    Context->Length = Request.FrameLength;
    Context->Direction = Request.Direction;
    Context->Buffer = ExAllocatePool2(POOL_FLAG_NON_PAGED,
                                      Request.FrameLength,
                                      OHF_POOL_TAG);
    if (Context->Buffer == NULL) {
        goto FailResources;
    }
    RtlCopyMemory(Context->Buffer,
                  (UCHAR *)SystemBuffer +
                      sizeof(OHFILTER_INJECT_REQUEST),
                  Request.FrameLength);
    Context->Mdl = NdisAllocateMdl(Adapter->FilterHandle,
                                   Context->Buffer,
                                   Request.FrameLength);
    if (Context->Mdl == NULL) {
        goto FailResources;
    }
    Nbl = NdisAllocateNetBufferAndNetBufferList(
        Pool, 16, 0, Context->Mdl, 0, Request.FrameLength);
    if (Nbl == NULL) {
        goto FailResources;
    }
    if (NET_BUFFER_LIST_CONTEXT_DATA_SIZE(Nbl) < sizeof(Context)) {
        /* No debería ocurrir con ContextSize=16 en el pool (C-01);
         * si ocurriera, liberar el NBL sin tocar su contexto y
         * dejar Context en nuestras manos para FailResources. */
        NdisFreeNetBufferList(Nbl);
        Nbl = NULL;
        goto FailResources;
    }
    RtlCopyMemory(NET_BUFFER_LIST_CONTEXT_DATA_START(Nbl), &Context,
                  sizeof(Context));
    Context = NULL; /* ya es del NBL: lo libera la compleción */

    /* Pendiente de Pause antes de leer State, mismo orden
     * anti-carrera que Send/Receive: si Pause ya cerró la puerta,
     * rechazamos y liberamos; si aún no, Pause esperará a que la
     * compleción descuente este pendiente. */
    if (Down) {
        InterlockedIncrement(&Adapter->OutstandingSends);
    } else {
        InterlockedIncrement(&Adapter->OutstandingReceives);
    }
    if (OhfAtomicRead(&Adapter->State) != OHFILTER_STATE_RUNNING) {
        if (Down) {
            InterlockedDecrement(&Adapter->OutstandingSends);
        } else {
            InterlockedDecrement(&Adapter->OutstandingReceives);
        }
        OhfMaybeCompletePause(Adapter);
        InterlockedIncrement64(&Adapter->InjectFailed);
        OhfFreeInjectedNbl(Nbl);
        OhfDereferenceAdapter(Adapter);
        return STATUS_INVALID_DEVICE_STATE;
    }

    /* Contar y capturar igual que el tráfico ajeno, antes de
     * entregar el NBL: después de entregarlo ya no es nuestro. */
    if (Down) {
        InterlockedIncrement64(&Adapter->TxPackets);
        InterlockedAdd64(&Adapter->TxBytes, (LONG64)Request.FrameLength);
        OhfCaptureChain(Adapter, Nbl, OHFILTER_CAPTURE_DIR_TX);
    } else {
        InterlockedIncrement64(&Adapter->RxPackets);
        InterlockedAdd64(&Adapter->RxBytes, (LONG64)Request.FrameLength);
        OhfCaptureChain(Adapter, Nbl, OHFILTER_CAPTURE_DIR_RX);
    }
    InterlockedIncrement64(&Adapter->InjectedPackets);

    /* Salida antes de entregar: tras la entrega el NBL puede
     * completarse y liberarse síncronamente, y aunque el adaptador
     * sigue vivo por nuestra referencia, no hace falta tocar nada
     * más que soltarla. */
    RtlZeroMemory(Status, sizeof(*Status));
    Status->Size = sizeof(OHFILTER_INJECT_STATUS);
    Status->Version = OHFILTER_PROTOCOL_VERSION;
    Status->Direction = Request.Direction;
    Status->IfIndex = Adapter->IfIndex;
    Status->NetLuid = Adapter->NetLuid;
    Status->Injected = OhfAtomicRead64(&Adapter->InjectedPackets);
    Status->Failed = OhfAtomicRead64(&Adapter->InjectFailed);
    *Information = sizeof(OHFILTER_INJECT_STATUS);

    if (Down) {
        /* Hacia la red. Puerto 0 (default), sin bandera de
         * DISPATCH_LEVEL: estamos a PASSIVE_LEVEL en el IOCTL. La
         * compleción llega a OhfSendNetBufferListsComplete, que
         * reconoce el NBL por el pool y lo libera. */
        NdisFSendNetBufferLists(Adapter->FilterHandle, Nbl, 0, 0);
    } else {
        /* Hacia la pila local, sin RESOURCES: los protocolos pueden
         * retener el NBL y lo devuelven por OhfReturnNetBufferLists,
         * que lo reconoce por el pool y lo libera. Pause drena este
         * pendiente igual que una recepción ajena. */
        NdisFIndicateReceiveNetBufferLists(Adapter->FilterHandle, Nbl,
                                           0, 1, 0);
    }

    OhfDereferenceAdapter(Adapter);
    return STATUS_SUCCESS;

FailResources:
    InterlockedIncrement64(&Adapter->InjectFailed);
    if (Nbl != NULL) {
        OhfFreeInjectedNbl(Nbl);
    } else if (Context != NULL) {
        if (Context->Mdl != NULL) {
            NdisFreeMdl(Context->Mdl);
        }
        if (Context->Buffer != NULL) {
            ExFreePoolWithTag(Context->Buffer, OHF_POOL_TAG);
        }
        ExFreePoolWithTag(Context, OHF_POOL_TAG);
    }
    OhfDereferenceAdapter(Adapter);
    return STATUS_INSUFFICIENT_RESOURCES;
}


/* Rellena el estado de consumo. Llamar con ConsumeLock tomado. */
static VOID OhfConsumeFillStatus(OHFILTER_CONSUME_STATUS *Status)
{
    RtlZeroMemory(Status, sizeof(*Status));
    Status->Size = sizeof(OHFILTER_CONSUME_STATUS);
    Status->Version = OHFILTER_PROTOCOL_VERSION;
    Status->Enabled =
        (OhfAtomicRead(&g_Ohf.ConsumeEnabled) != 0) ? 1u : 0u;
    if (Status->Enabled != 0) {
        Status->DownstreamIfIndex = g_Ohf.ConsumeConfig.DownstreamIfIndex;
        Status->UpstreamIfIndex = g_Ohf.ConsumeConfig.UpstreamIfIndex;
        Status->DownstreamNetLuid = g_Ohf.ConsumeConfig.DownstreamNetLuid;
        Status->UpstreamNetLuid = g_Ohf.ConsumeConfig.UpstreamNetLuid;
    }
    Status->ConsumedClient = OhfAtomicRead64(&g_Ohf.ConsumedClient);
    Status->ConsumedUpstream = OhfAtomicRead64(&g_Ohf.ConsumedUpstream);
}

/* IOCTL SET_CONSUME: encender/apagar el consumo NAT. Validacion
 * completa antes de tocar el estado: cualquier duda devuelve
 * STATUS_INVALID_PARAMETER y el estado anterior no cambia. Los
 * adaptadores deben existir (IfIndex y NetLuid casando) y ser
 * distintos; la mascara debe ser contigua /8../30, la gateway estar
 * dentro de la red interna, la IP externa fuera de ella y el rango
 * de puertos ser valido con al menos 1024 puertos. */
static NTSTATUS OhfIoctlSetConsume(PVOID SystemBuffer,
                                   ULONG InputLength,
                                   ULONG OutputLength,
                                   ULONG_PTR *Information)
{
    OHFILTER_CONSUME_CONFIG Config;
    OHFILTER_CONSUME_STATUS *Status =
        (OHFILTER_CONSUME_STATUS *)SystemBuffer;
    KIRQL OldIrql;

    if (SystemBuffer == NULL ||
        InputLength != sizeof(OHFILTER_CONSUME_CONFIG) ||
        OutputLength != sizeof(OHFILTER_CONSUME_STATUS)) {
        return STATUS_INVALID_PARAMETER;
    }
    RtlCopyMemory(&Config, SystemBuffer, sizeof(Config));
    if (Config.Size != sizeof(OHFILTER_CONSUME_CONFIG) ||
        Config.Version != OHFILTER_PROTOCOL_VERSION ||
        Config.Enabled > 1 || Config.Flags != 0 ||
        Config.Reserved != 0 || Config.Reserved1 != 0) {
        return STATUS_INVALID_PARAMETER;
    }

    if (Config.Enabled == 0) {
        OhfConsumeDisable();
        KeAcquireSpinLock(&g_Ohf.ConsumeLock, &OldIrql);
        OhfConsumeFillStatus(Status);
        KeReleaseSpinLock(&g_Ohf.ConsumeLock, OldIrql);
        OHF_TRACE("consumo NAT apagado\n");
        *Information = sizeof(OHFILTER_CONSUME_STATUS);
        return STATUS_SUCCESS;
    }

    {
        UINT32 Network = OhfIpv4FromBytes(Config.InternalNetwork);
        UINT32 Mask = OhfIpv4FromBytes(Config.InternalMask);
        UINT32 Gateway = OhfIpv4FromBytes(Config.GatewayIp);
        UINT32 External = OhfIpv4FromBytes(Config.ExternalIp);
        UINT32 Inverted = ~Mask;
        OHF_ADAPTER *Downstream;
        OHF_ADAPTER *Upstream;

        /* Mascara contigua: ~Mask debe ser de la forma 2^n - 1. */
        if (Mask == 0 || (Inverted & (Inverted + 1)) != 0 ||
            Mask < 0xFF000000u || Mask > 0xFFFFFFFCu ||
            (Network & Inverted) != 0 ||
            (Gateway & Mask) != Network || Gateway == Network ||
            Gateway == (Network | Inverted) ||
            (External & Mask) == Network || External == 0 ||
            External == 0xFFFFFFFFu || (External >> 28) == 0xE ||
            Config.DownstreamIfIndex == 0 ||
            Config.UpstreamIfIndex == 0 ||
            Config.DownstreamNetLuid == 0 ||
            Config.UpstreamNetLuid == 0 ||
            (Config.DownstreamIfIndex == Config.UpstreamIfIndex &&
             Config.DownstreamNetLuid == Config.UpstreamNetLuid) ||
            /* Rango sin desbordamiento (M-14): antes
             * PortRangeStart+1023 desbordaba con Start cercano a
             * 2^32 y se aceptaba un rango imposible Start>End. */
            Config.PortRangeStart < 1024 ||
            Config.PortRangeStart > 65535 ||
            Config.PortRangeEnd > 65535 ||
            Config.PortRangeEnd < Config.PortRangeStart ||
            (Config.PortRangeEnd - Config.PortRangeStart) < 1023) {
            return STATUS_INVALID_PARAMETER;
        }

        Downstream = OhfFindAdapter(Config.DownstreamIfIndex,
                                    Config.DownstreamNetLuid);
        if (Downstream == NULL) {
            return STATUS_NOT_FOUND;
        }
        Upstream = OhfFindAdapter(Config.UpstreamIfIndex,
                                  Config.UpstreamNetLuid);
        if (Upstream == NULL) {
            OhfDereferenceAdapter(Downstream);
            return STATUS_NOT_FOUND;
        }
        if (Downstream == Upstream) {
            OhfDereferenceAdapter(Downstream);
            OhfDereferenceAdapter(Upstream);
            return STATUS_INVALID_PARAMETER;
        }

        /* Retener las referencias hasta publicar (B-05): antes se
         * soltaban aquí y la configuración se publicaba después,
         * con una ventana en la que un adaptador podía
         * desadjuntarse entre la validación y la publicación.
         * Revalidar justo antes de publicar que ambos siguen en la
         * lista global y no están en Detach; la configuración es
         * numérica (IfIndex/NetLuid), así que un detach posterior
         * a la publicación simplemente deja el consumo sin
         * adaptador que case, nunca un puntero colgando. */
        if (!OhfAdapterStillListed(Downstream) ||
            !OhfAdapterStillListed(Upstream) ||
            OhfAtomicRead(&Downstream->State) ==
                OHFILTER_STATE_DETACHING ||
            OhfAtomicRead(&Upstream->State) ==
                OHFILTER_STATE_DETACHING) {
            OhfDereferenceAdapter(Downstream);
            OhfDereferenceAdapter(Upstream);
            return STATUS_NOT_FOUND;
        }

        KeAcquireSpinLock(&g_Ohf.ConsumeLock, &OldIrql);
        RtlCopyMemory(&g_Ohf.ConsumeConfig, &Config, sizeof(Config));
        InterlockedExchange(&g_Ohf.ConsumeEnabled, 1);
        OhfConsumeFillStatus(Status);
        KeReleaseSpinLock(&g_Ohf.ConsumeLock, OldIrql);

        OhfDereferenceAdapter(Downstream);
        OhfDereferenceAdapter(Upstream);
    }

    OHF_TRACE("consumo NAT encendido (downstream IfIndex %u, "
              "upstream IfIndex %u, puertos %u-%u)\n",
              Config.DownstreamIfIndex, Config.UpstreamIfIndex,
              Config.PortRangeStart, Config.PortRangeEnd);
    *Information = sizeof(OHFILTER_CONSUME_STATUS);
    return STATUS_SUCCESS;
}

static NTSTATUS OhfDispatchDeviceControl(PDEVICE_OBJECT DeviceObject,
                                         PIRP Irp)
{
    PIO_STACK_LOCATION Stack = IoGetCurrentIrpStackLocation(Irp);
    ULONG IoControlCode =
        Stack->Parameters.DeviceIoControl.IoControlCode;
    ULONG InputLength =
        Stack->Parameters.DeviceIoControl.InputBufferLength;
    ULONG OutputLength =
        Stack->Parameters.DeviceIoControl.OutputBufferLength;
    PVOID SystemBuffer = Irp->AssociatedIrp.SystemBuffer;
    ULONG_PTR Information = 0;
    NTSTATUS Status;

    UNREFERENCED_PARAMETER(DeviceObject);

    switch (IoControlCode) {
    case OHFILTER_IOCTL_GET_VERSION:
        Status = OhfIoctlGetVersion(SystemBuffer, InputLength,
                                    OutputLength, &Information);
        break;
    case OHFILTER_IOCTL_GET_COUNTERS:
        Status = OhfIoctlGetCounters(SystemBuffer, InputLength,
                                     OutputLength, &Information);
        break;
    case OHFILTER_IOCTL_RESET_COUNTERS:
        Status = OhfIoctlResetCounters(SystemBuffer, InputLength,
                                       OutputLength, &Information);
        break;
    case OHFILTER_IOCTL_SET_CAPTURE:
        Status = OhfIoctlSetCapture(SystemBuffer, InputLength,
                                    OutputLength, &Information);
        break;
    case OHFILTER_IOCTL_READ_CAPTURE:
        Status = OhfIoctlReadCapture(SystemBuffer, InputLength,
                                     OutputLength, &Information);
        break;
    case OHFILTER_IOCTL_INJECT:
        Status = OhfIoctlInject(SystemBuffer, InputLength,
                                OutputLength, &Information);
        break;
    case OHFILTER_IOCTL_SET_CONSUME:
        Status = OhfIoctlSetConsume(SystemBuffer, InputLength,
                                    OutputLength, &Information);
        break;
    default:
        Status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }

    if (!NT_SUCCESS(Status)) {
        Information = 0;
    }
    Irp->IoStatus.Status = Status;
    Irp->IoStatus.Information = Information;
    IoCompleteRequest(Irp, IO_NO_INCREMENT);
    return Status;
}


/* Etapas de inicialización registradas en el registro (valores
 * LastInitStage/LastInitStatus bajo la clave del servicio) para
 * diagnosticar un fallo de arranque sin depurador kernel: el
 * instalador los lee si sc start falla (p. ej. ERROR 487). */
#define OHF_INIT_STAGE0       0
#define OHF_INIT_ENTRY        1
#define OHF_INIT_DEVICE       2
#define OHF_INIT_SECURITY     3
#define OHF_INIT_SYMLINK      4
#define OHF_INIT_REGISTER     5
#define OHF_INIT_OK           6

/* Diagnostico primitivo a proposito (correccion 5): ruta fija de la
 * clave del servicio y ZwCreateKey, sin depender de RegistryPath ni
 * de g_Ohf. La version anterior copiaba RegistryPath a g_Ohf y abria
 * con ZwOpenKey en silencio: si esa copia/apertura fallaba, no quedaba
 * LastInitStage y parecia que DriverEntry nunca corrio. Ahora la
 * etapa 0 se escribe como primera accion de DriverEntry; si ni eso
 * aparece, el fallo esta en la carga de la imagen antes de
 * DriverEntry (ver ohfilter-min, variante de aislamiento). */
static VOID OhfRecordInit(ULONG Stage, NTSTATUS Status)
{
    OBJECT_ATTRIBUTES Attr;
    HANDLE Key = NULL;
    UNICODE_STRING KeyPath;
    UNICODE_STRING Name;
    NTSTATUS S;

    RtlInitUnicodeString(&KeyPath,
        L"\\Registry\\Machine\\SYSTEM\\CurrentControlSet\\Services\\"
        L"OpenHotspotFilter");
    InitializeObjectAttributes(&Attr, &KeyPath,
                               OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
                               NULL, NULL);
    S = ZwCreateKey(&Key, KEY_SET_VALUE, &Attr, 0, NULL,
                    REG_OPTION_NON_VOLATILE, NULL);
    if (!NT_SUCCESS(S)) {
        DbgPrintEx(DPFLTR_IHVNETWORK_ID, DPFLTR_ERROR_LEVEL,
                   "ohfilter: ZwCreateKey etapa %lu fallo 0x%08x\n",
                   Stage, S);
        return;
    }
    RtlInitUnicodeString(&Name, L"LastInitStage");
    ZwSetValueKey(Key, &Name, 0, REG_DWORD, &Stage, sizeof(Stage));
    RtlInitUnicodeString(&Name, L"LastInitStatus");
    ZwSetValueKey(Key, &Name, 0, REG_DWORD, &Status, sizeof(Status));
    ZwClose(Key);
}

/* Seguridad del dispositivo de control: IoCreateDeviceSecure con
 * SDDL_DEVOBJ_SYS_ALL_ADM_ALL = D:P(A;;GA;;;SY)(A;;GA;;;BA), es
 * decir SYSTEM y administradores con GENERIC_ALL y nadie mas; es la
 * via estandar documentada para dispositivos de control legacy y
 * aplica la DACL atomicamente al crear el objeto (sin ventana con
 * la ACL por defecto). Requiere wdmsec.lib, presente en el WDK de
 * NuGet que usa el build MSVC de GitHub Actions.
 *
 * Historia: la correccion 4 sustituyo esto por IoCreateDevice +
 * ZwSetSecurityObject pasandole el PDEVICE_OBJECT, pero esa API
 * espera un HANDLE: con el binario MSVC (el primero que cargo) la
 * etapa 3 fallo con STATUS_INVALID_HANDLE (0xC0000008, ERROR 6).
 * wdmsec nunca fue el problema: el ERROR 487 que lo hizo sospechoso
 * era del binario cruzado clang/lld, confirmado cuando el minimo
 * MSVC cargo RUNNING.
 *
 * GUID de clase propio del dispositivo (no es el UniqueName del
 * filtro ni una clase PnP): IoCreateDeviceSecure lo usa para que un
 * administrador pueda sobrescribir la SDDL por defecto en
 * Control\Class\{GUID}. Debe ser estable entre versiones. */
static const GUID OhfDeviceClassGuid = {
    0xb5da59f3, 0x4d71, 0x4331,
    { 0xa4, 0x7c, 0x1f, 0x09, 0xba, 0xa4, 0xbf, 0xc5 }
};


static NDIS_STATUS OhfSetOptions(NDIS_HANDLE NdisFilterDriverHandle,
                                 NDIS_HANDLE FilterDriverContext)
{
    UNREFERENCED_PARAMETER(NdisFilterDriverHandle);
    UNREFERENCED_PARAMETER(FilterDriverContext);
    /* Sin opciones que negociar; handler presente porque parte de la
     * documentación y los samples lo tratan como obligatorio. */
    return NDIS_STATUS_SUCCESS;
}

/* ------------------------------------------------------------------ */
/* DriverEntry / Unload                                                */
/* ------------------------------------------------------------------ */

/* Orden de arranque: primero el dispositivo de control (con ACL
 * restrictiva) y después el registro NDIS. Así, cuando NDIS empiece
 * a adjuntarnos a adaptadores, el work item de MAC ya tiene device
 * object y el servicio ya puede abrir el dispositivo. Si algo falla,
 * se deshace en orden inverso y DriverEntry devuelve el error: el
 * driver no queda cargado a medias. */
NTSTATUS DriverEntry(PDRIVER_OBJECT DriverObject,
                     PUNICODE_STRING RegistryPath)
{
    UNICODE_STRING DeviceName;
    UNICODE_STRING SymlinkName;
    NDIS_FILTER_DRIVER_CHARACTERISTICS Characteristics;
    NDIS_STRING FriendlyName;
    NDIS_STRING UniqueName;
    NDIS_STRING ServiceName;
    NTSTATUS Status;
    NDIS_STATUS NdisStatus;

    /* Primera accion: si esto no queda en el registro, DriverEntry
     * no llego a ejecutarse (carga de imagen) o ZwCreateKey falla. */
    OhfRecordInit(OHF_INIT_STAGE0, STATUS_SUCCESS);
    RtlZeroMemory(&g_Ohf, sizeof(g_Ohf));
    if (RegistryPath != NULL && RegistryPath->Buffer != NULL &&
        RegistryPath->Length <
            sizeof(g_Ohf.RegistryPathBuffer) - sizeof(WCHAR)) {
        RtlCopyMemory(g_Ohf.RegistryPathBuffer, RegistryPath->Buffer,
                      RegistryPath->Length);
        g_Ohf.RegistryPath.Buffer = g_Ohf.RegistryPathBuffer;
        g_Ohf.RegistryPath.Length = RegistryPath->Length;
        g_Ohf.RegistryPath.MaximumLength =
            sizeof(g_Ohf.RegistryPathBuffer);
    }
    OhfRecordInit(OHF_INIT_ENTRY, STATUS_SUCCESS);
    InitializeListHead(&g_Ohf.AdapterList);
    KeInitializeSpinLock(&g_Ohf.AdapterListLock);
    KeInitializeSpinLock(&g_Ohf.CaptureLock);
    KeInitializeSpinLock(&g_Ohf.ConsumeLock);

    DriverObject->DriverUnload = OhfUnload;
    DriverObject->MajorFunction[IRP_MJ_CREATE] = OhfDispatchCreateClose;
    DriverObject->MajorFunction[IRP_MJ_CLOSE] = OhfDispatchCreateClose;
    DriverObject->MajorFunction[IRP_MJ_DEVICE_CONTROL] =
        OhfDispatchDeviceControl;

    RtlInitUnicodeString(&DeviceName, OHF_DEVICE_NAME);
    RtlInitUnicodeString(&SymlinkName, OHF_SYMLINK_NAME);

    /* FILE_DEVICE_SECURE_OPEN: la ACL se comprueba tambien al abrir
     * por el enlace simbolico, no solo por el nombre NT. Sin
     * extension de dispositivo: el estado vive en g_Ohf. Exclusivo =
     * FALSE: el servicio puede reabrir tras un reinicio sin esperar
     * a que el handle anterior se cierre del todo.
     * IoCreateDeviceSecure aplica la DACL (SYSTEM + administradores,
     * GENERIC_ALL) al crear el objeto: no hay ventana con la ACL
     * por defecto ni paso de seguridad separado que pueda fallar
     * despues. Las etapas DEVICE y SECURITY registran el mismo
     * Status porque creacion y DACL son una sola operacion. */
    Status = IoCreateDeviceSecure(DriverObject, 0, &DeviceName,
                                  FILE_DEVICE_NETWORK,
                                  FILE_DEVICE_SECURE_OPEN, FALSE,
                                  &SDDL_DEVOBJ_SYS_ALL_ADM_ALL,
                                  &OhfDeviceClassGuid,
                                  &g_Ohf.ControlDevice);
    OhfRecordInit(OHF_INIT_DEVICE, Status);
    OhfRecordInit(OHF_INIT_SECURITY, Status);
    if (!NT_SUCCESS(Status)) {
        OHF_TRACE("IoCreateDeviceSecure fallo 0x%08x\n", Status);
        g_Ohf.ControlDevice = NULL;
        return Status;
    }

    Status = IoCreateSymbolicLink(&SymlinkName, &DeviceName);
    OhfRecordInit(OHF_INIT_SYMLINK, Status);
    if (!NT_SUCCESS(Status)) {
        OHF_TRACE("IoCreateSymbolicLink fallo 0x%08x\n", Status);
        IoDeleteDevice(g_Ohf.ControlDevice);
        g_Ohf.ControlDevice = NULL;
        return Status;
    }
    g_Ohf.SymbolicLinkCreated = TRUE;

    /* Características NDIS 6.30 (revisión 2: incluye OID directo).
     * SetOptionsHandler implementado (sin opciones que negociar);
     * SetFilterModuleOptionsHandler a NULL, opcional en la v0. Flags a 0 (reservado).
     * Todos los handlers de datos/OID/estado están implementados,
     * aunque la mayoría sean pass-through: un handler NULL en datos
     * haría que NDIS saltara el filtro y no contaríamos nada. */
    RtlZeroMemory(&Characteristics, sizeof(Characteristics));
    Characteristics.Header.Type =
        NDIS_OBJECT_TYPE_FILTER_DRIVER_CHARACTERISTICS;
    Characteristics.Header.Revision =
        NDIS_FILTER_CHARACTERISTICS_REVISION_2;
    Characteristics.Header.Size =
        NDIS_SIZEOF_FILTER_DRIVER_CHARACTERISTICS_REVISION_2;

    RtlInitUnicodeString(&FriendlyName, OHF_FRIENDLY_NAME);
    RtlInitUnicodeString(&UniqueName, OHF_UNIQUE_NAME);
    RtlInitUnicodeString(&ServiceName, OHF_SERVICE_NAME);
    Characteristics.FriendlyName = FriendlyName;
    Characteristics.UniqueName = UniqueName;
    Characteristics.ServiceName = ServiceName;

    Characteristics.MajorNdisVersion = 6;
    Characteristics.MinorNdisVersion = 30;
    Characteristics.MajorDriverVersion = OHFILTER_DRIVER_MAJOR;
    Characteristics.MinorDriverVersion = OHFILTER_DRIVER_MINOR;
    Characteristics.Flags = 0;

    /* Todos los handlers opcionales registrados: la escalera de
     * biseccion se completo el 2026-12-28 (full RUNNING en el MiniOS
     * de Leo) y los defines de biseccion se retiraron al entrar en
     * la fase de captura. CancelOidRequestHandler y
     * CancelDirectOidRequestHandler a NULL a proposito (boilerplate
     * ndislwf): NDIS cancela el clon automaticamente. */
    Characteristics.SetOptionsHandler = OhfSetOptions;
    Characteristics.SetFilterModuleOptionsHandler = NULL;
    Characteristics.AttachHandler = OhfAttach;
    Characteristics.DetachHandler = OhfDetach;
    Characteristics.RestartHandler = OhfRestart;
    Characteristics.PauseHandler = OhfPause;
    Characteristics.SendNetBufferListsHandler = OhfSendNetBufferLists;
    Characteristics.SendNetBufferListsCompleteHandler =
        OhfSendNetBufferListsComplete;
    Characteristics.ReceiveNetBufferListsHandler =
        OhfReceiveNetBufferLists;
    Characteristics.ReturnNetBufferListsHandler =
        OhfReturnNetBufferLists;
    Characteristics.CancelSendNetBufferListsHandler =
        OhfCancelSendNetBufferLists;
    Characteristics.OidRequestHandler = OhfOidRequest;
    Characteristics.OidRequestCompleteHandler = OhfOidRequestComplete;
    Characteristics.DevicePnPEventNotifyHandler =
        OhfDevicePnPEventNotify;
    Characteristics.NetPnPEventHandler = OhfNetPnPEvent;
    Characteristics.StatusHandler = OhfStatus;
    Characteristics.DirectOidRequestHandler = OhfDirectOidRequest;
    Characteristics.DirectOidRequestCompleteHandler =
        OhfDirectOidRequestComplete;

    NdisStatus = NdisFRegisterFilterDriver(DriverObject, NULL,
                                           &Characteristics,
                                           &g_Ohf.FilterDriverHandle);
    OhfRecordInit(OHF_INIT_REGISTER, (NTSTATUS)NdisStatus);
    if (NdisStatus != NDIS_STATUS_SUCCESS) {
        OHF_TRACE("NdisFRegisterFilterDriver fallo 0x%08x\n",
                  NdisStatus);
        IoDeleteSymbolicLink(&SymlinkName);
        g_Ohf.SymbolicLinkCreated = FALSE;
        IoDeleteDevice(g_Ohf.ControlDevice);
        g_Ohf.ControlDevice = NULL;
        return (NTSTATUS)NdisStatus;
    }

    OhfRecordInit(OHF_INIT_OK, STATUS_SUCCESS);
    OHF_TRACE("cargado v%u.%u protocolo IOCTL %u\n",
              OHFILTER_DRIVER_MAJOR, OHFILTER_DRIVER_MINOR,
              OHFILTER_PROTOCOL_VERSION);
    return STATUS_SUCCESS;
}

/* Descarga: primero desregistrar el filtro (NDIS pausa y desadjunta
 * todos los módulos y espera a que Detach termine, incluido el
 * rundown de referencias), después retirar enlace y dispositivo.
 * Invertir el orden dejaría work items sin device object.
 *
 * Si el servicio aún tiene el dispositivo abierto, IoDeleteDevice lo
 * marca para borrado y el objeto sobrevive hasta el último cierre;
 * el contrato con el servicio es cerrar el handle antes de parar el
 * driver. Los IOCTL que llegaran tras desregistrar verían la lista
 * vacía y devolverían cero adaptadores, sin tocar memoria liberada. */
static VOID OhfUnload(PDRIVER_OBJECT DriverObject)
{
    UNICODE_STRING SymlinkName;

    UNREFERENCED_PARAMETER(DriverObject);

    if (g_Ohf.FilterDriverHandle != NULL) {
        NdisFDeregisterFilterDriver(g_Ohf.FilterDriverHandle);
        g_Ohf.FilterDriverHandle = NULL;
    }

    /* Ya no hay handlers de datos: apagar consumo y captura antes
     * de retirar el dispositivo. */
    OhfConsumeDisable();
    OhfCaptureDisableAndFree();

    if (g_Ohf.SymbolicLinkCreated) {
        RtlInitUnicodeString(&SymlinkName, OHF_SYMLINK_NAME);
        IoDeleteSymbolicLink(&SymlinkName);
        g_Ohf.SymbolicLinkCreated = FALSE;
    }

    if (g_Ohf.ControlDevice != NULL) {
        if (OhfAtomicRead(&g_Ohf.OpenHandleCount) != 0) {
            OHF_TRACE("descarga con %ld handles abiertos; el "
                      "servicio debe cerrar antes de parar\n",
                      OhfAtomicRead(&g_Ohf.OpenHandleCount));
        }
        IoDeleteDevice(g_Ohf.ControlDevice);
        g_Ohf.ControlDevice = NULL;
    }

    OHF_TRACE("descargado\n");
}
