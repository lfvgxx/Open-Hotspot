/*
 * ohfilter.c - ohfilter.sys: filtro ligero NDIS 6.30 (LWF) de
 * Open Hotspot, versión 0 (pass-through con contadores).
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
 *  - Cuenta paquetes/bytes TX y RX por adaptador sin tocar, copiar
 *    ni retener ningún NET_BUFFER_LIST: pass-through inmediato.
 *  - Expone un dispositivo de control con IOCTLs versionados para
 *    que el servicio lea contadores.
 *  - NO hace NAT, NO modifica paquetes, NO inyecta tráfico, NO
 *    descarta nada en estado Running. Eso llegará en fases
 *    posteriores; la v0 existe para validar attach/detach/pause,
 *    firma de prueba e instalación sin riesgo para la red (en
 *    particular, sin interferir con ICS).
 *
 * Decisiones de diseño que conviene conocer antes de tocar esto:
 *
 *  1. Contadores con InterlockedAdd64 y lecturas atómicas con
 *     InterlockedCompareExchange64(...,0,0). Sin locks en la ruta de
 *     datos: el único spinlock protege la lista global de
 *     adaptadores y solo se toma en attach/detach/IOCTL.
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

    /* Petición OID interna en vuelo, o NULL. Solo se accede con
     * operaciones interlocked de puntero: es el mecanismo que
     * distingue nuestra petición de las originadas por protocolos. */
    PVOID volatile InternalOidRequest;

    /* OID de protocolo clonados en vuelo (ver OhfOidRequest). */
    LIST_ENTRY PendingOidList;
    LIST_ENTRY PendingDirectOidList;
    KSPIN_LOCK PendingOidLock;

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

/* Estado global del driver. La lista de adaptadores es la única
 * estructura compartida entre ruta de datos (no la toca), handlers
 * PnP e IOCTL; el spinlock solo protege la lista, nunca los
 * contadores. */
typedef struct _OHF_GLOBALS {
    NDIS_HANDLE FilterDriverHandle;
    PDEVICE_OBJECT ControlDevice;
    BOOLEAN SymbolicLinkCreated;
    LIST_ENTRY AdapterList;
    KSPIN_LOCK AdapterListLock;
    volatile LONG OpenHandleCount;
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

typedef struct _OHF_OID_CLONE {
    LIST_ENTRY Link;
    PNDIS_OID_REQUEST Clone;
    PNDIS_OID_REQUEST Original;
    BOOLEAN Direct;
} OHF_OID_CLONE;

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
static VOID OhfCancelOidRequest(NDIS_HANDLE FilterModuleContext,
                                PVOID RequestId);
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
static VOID OhfCancelDirectOidRequest(NDIS_HANDLE FilterModuleContext,
                                      PVOID RequestId);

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
    InitializeListHead(&Adapter->PendingOidList);
    InitializeListHead(&Adapter->PendingDirectOidList);
    KeInitializeSpinLock(&Adapter->PendingOidLock);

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
 * PASSIVE_LEVEL, esperar es legal. Si un miniport nunca completara
 * nuestro OID de MAC, esta espera sería larga; es preferible a un
 * use-after-free, y NDIS tendría el mismo problema con cualquier
 * OID de protocolo pendiente en ese adaptador. */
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

    if (!OhfDereferenceAdapter(Adapter)) {
        KeWaitForSingleObject(&Adapter->RundownEvent, Executive,
                              KernelMode, FALSE, NULL);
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

#if !defined(OHF_BISECT_NO_MAC_OID) && !defined(OHF_BISECT_ATTACH_ONLY)
    if (OhfAtomicRead(&Adapter->MacValid) == 0) {
        OhfQueueMacQuery(Adapter);
    }
#endif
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
    ULONG ChainCount = 0;

    if (NetBufferLists == NULL) {
        return;
    }
    OhfCountChain(NetBufferLists, &ChainCount, NULL, NULL);

    /* Primero pasar hacia arriba, después descontar: si descontáramos
     * y completáramos un Pause antes de pasar la compleción, NDIS
     * podría avanzar a Detach mientras este handler aún usa el
     * contexto. */
    NdisFSendNetBufferListsComplete(Adapter->FilterHandle,
                                    NetBufferLists, SendCompleteFlags);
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
        InterlockedAdd64(&Adapter->RxPackets, (LONG64)Packets);
        InterlockedAdd64(&Adapter->RxBytes, (LONG64)Bytes);
        NdisFIndicateReceiveNetBufferLists(Adapter->FilterHandle,
                                           NetBufferLists, PortNumber,
                                           NumberOfNetBufferLists,
                                           ReceiveFlags);
        /* RESOURCES (NDIS_TEST_RECEIVE_CANNOT_PEND): NDIS NO llamará
         * a nuestro FilterReturnNetBufferLists; la propiedad de los
         * NBLs volvió al retornar la indicación. Hay que descontar
         * aquí los pendientes, o el contador se fuga y el siguiente
         * Pause nunca drena (causa probable del BSOD al enlazar:
         * Pause colgado + RX en Pausing). Patrón TrackReceives del
         * sample de Microsoft. Sin RESOURCES, descuenta Return. */
        if (NDIS_TEST_RECEIVE_CANNOT_PEND(ReceiveFlags)) {
            InterlockedAdd(&Adapter->OutstandingReceives,
                           -(LONG)ChainCount);
            OhfMaybeCompletePause(Adapter);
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
    ULONG ChainCount = 0;

    if (NetBufferLists == NULL) {
        return;
    }
    OhfCountChain(NetBufferLists, &ChainCount, NULL, NULL);

    /* Mismo orden que en SendComplete: primero devolver hacia abajo,
     * después descontar y quizá completar el Pause. */
    NdisFReturnNetBufferLists(Adapter->FilterHandle, NetBufferLists,
                              ReturnFlags);
    InterlockedAdd(&Adapter->OutstandingReceives, -(LONG)ChainCount);
    OhfMaybeCompletePause(Adapter);
}

/* ------------------------------------------------------------------ */
/* OID, estado y PnP: pass-through                                     */
/* ------------------------------------------------------------------ */

/* OID de protocolo: se pasa hacia abajo sin tocar. Si NdisFOidRequest
 * devuelve PENDING, la compleción llegará a OhfOidRequestComplete y
 * allí se pasará hacia arriba; si devuelve un estado final, se
 * devuelve tal cual y el handler de compleción no será llamado
 * (contrato NDIS). No contamos OID pendientes para Pause: NDIS
 * secuencia pause/detach respecto a los OID de protocolo, igual que
 * en el sample oficial; los únicos OID que originamos nosotros (MAC)
 * están protegidos por refcount. */
/* OID de protocolo: CLONAR siempre, nunca reenviar el original.
 * Reenviar el NDIS_OID_REQUEST ajeno tal cual (RequestHandle del
 * protocolo) rompe el contrato de filtro: NDIS espera que el filtro
 * origine su propia petición clonada con su FilterHandle y complete
 * el original en OidRequestComplete. Hacerlo mal es candidato a
 * KMODE_EXCEPTION_NOT_HANDLED dentro de ndis.sys al enlazar, cuando
 * los protocolos lanzan su ráfaga de OID (tercer BSOD: minimal sin
 * handlers OID cargaba, nomac con pass-through OID crasheaba).
 * Patrón del sample oficial ndislwf. */
static VOID OhfOidCopyResult(PNDIS_OID_REQUEST Original,
                             PNDIS_OID_REQUEST Clone)
{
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

static NDIS_STATUS OhfOidForward(OHF_ADAPTER *Adapter,
                                 PNDIS_OID_REQUEST OidRequest,
                                 BOOLEAN Direct)
{
    OHF_OID_CLONE *Ctx;
    PNDIS_OID_REQUEST Clone = NULL;
    NDIS_STATUS Status;
    KIRQL OldIrql;

    Ctx = (OHF_OID_CLONE *)ExAllocatePool2(POOL_FLAG_NON_PAGED,
                                           sizeof(OHF_OID_CLONE),
                                           OHF_POOL_TAG);
    if (Ctx == NULL) {
        return NDIS_STATUS_RESOURCES;
    }
    Status = NdisAllocateCloneOidRequest(Adapter->FilterHandle,
                                         OidRequest, OHF_POOL_TAG,
                                         &Clone);
    if (Status != NDIS_STATUS_SUCCESS) {
        ExFreePoolWithTag(Ctx, OHF_POOL_TAG);
        return Status;
    }
    Ctx->Clone = Clone;
    Ctx->Original = OidRequest;
    Ctx->Direct = Direct;
    Clone->RequestHandle = Adapter->FilterHandle;
    RtlCopyMemory(Clone->SourceReserved, &Ctx, sizeof(Ctx));

    KeAcquireSpinLock(&Adapter->PendingOidLock, &OldIrql);
    InsertTailList(Direct ? &Adapter->PendingDirectOidList
                          : &Adapter->PendingOidList, &Ctx->Link);
    KeReleaseSpinLock(&Adapter->PendingOidLock, OldIrql);

    Status = Direct ? NdisFDirectOidRequest(Adapter->FilterHandle, Clone)
                    : NdisFOidRequest(Adapter->FilterHandle, Clone);
    if (Status != NDIS_STATUS_PENDING) {
        KeAcquireSpinLock(&Adapter->PendingOidLock, &OldIrql);
        RemoveEntryList(&Ctx->Link);
        KeReleaseSpinLock(&Adapter->PendingOidLock, OldIrql);
        OhfOidCopyResult(OidRequest, Clone);
        NdisFreeCloneOidRequest(Adapter->FilterHandle, Clone);
        ExFreePoolWithTag(Ctx, OHF_POOL_TAG);
    }
    return Status;
}

static VOID OhfOidCompleteCommon(OHF_ADAPTER *Adapter,
                                 PNDIS_OID_REQUEST Clone,
                                 NDIS_STATUS Status, BOOLEAN Direct)
{
    OHF_OID_CLONE *Ctx;
    PNDIS_OID_REQUEST Original;
    KIRQL OldIrql;

    RtlCopyMemory(&Ctx, Clone->SourceReserved, sizeof(Ctx));
    Original = Ctx->Original;

    KeAcquireSpinLock(&Adapter->PendingOidLock, &OldIrql);
    RemoveEntryList(&Ctx->Link);
    KeReleaseSpinLock(&Adapter->PendingOidLock, OldIrql);

    OhfOidCopyResult(Original, Clone);
    NdisFreeCloneOidRequest(Adapter->FilterHandle, Clone);
    ExFreePoolWithTag(Ctx, OHF_POOL_TAG);

    if (Direct) {
        NdisFDirectOidRequestComplete(Adapter->FilterHandle, Original,
                                      Status);
    } else {
        NdisFOidRequestComplete(Adapter->FilterHandle, Original, Status);
    }
}

static VOID OhfOidCancelCommon(OHF_ADAPTER *Adapter, PVOID RequestId,
                               BOOLEAN Direct)
{
    PLIST_ENTRY Head = Direct ? &Adapter->PendingDirectOidList
                              : &Adapter->PendingOidList;
    PLIST_ENTRY Entry;
    BOOLEAN Found = FALSE;
    KIRQL OldIrql;

    KeAcquireSpinLock(&Adapter->PendingOidLock, &OldIrql);
    for (Entry = Head->Flink; Entry != Head; Entry = Entry->Flink) {
        OHF_OID_CLONE *Ctx = CONTAINING_RECORD(Entry, OHF_OID_CLONE, Link);
        if (Ctx->Original->RequestId == RequestId) {
            Found = TRUE;
            break;
        }
    }
    KeReleaseSpinLock(&Adapter->PendingOidLock, OldIrql);

    if (Found) {
        if (Direct) {
            NdisFCancelDirectOidRequest(Adapter->FilterHandle, RequestId);
        } else {
            NdisFCancelOidRequest(Adapter->FilterHandle, RequestId);
        }
    }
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

        RtlCopyMemory(&Query, OidRequest->SourceReserved,
                      sizeof(Query));
        BytesWritten = OidRequest->DATA.QUERY_INFORMATION.BytesWritten;
        OhfMacQueryComplete(Query, Status, BytesWritten);
        return;
    }

    OhfOidCompleteCommon(Adapter, OidRequest, Status, FALSE);
}

static VOID OhfCancelOidRequest(NDIS_HANDLE FilterModuleContext,
                                PVOID RequestId)
{
    OhfOidCancelCommon((OHF_ADAPTER *)FilterModuleContext, RequestId,
                       FALSE);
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

static VOID OhfCancelDirectOidRequest(NDIS_HANDLE FilterModuleContext,
                                      PVOID RequestId)
{
    OhfOidCancelCommon((OHF_ADAPTER *)FilterModuleContext, RequestId,
                       TRUE);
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
        /* Abandonamos la espera, no la petición: el contexto y la
         * referencia al adaptador siguen vivos en manos de la
         * compleción, que liberará todo cuando el miniport responda.
         * Detach esperará ese rundown si llega antes. */
        OHF_TRACE("timeout OID MAC en %ws; complecion tardia "
                  "liberara el contexto\n",
                  Adapter->InstanceName);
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
        InterlockedDecrement(&g_Ohf.OpenHandleCount);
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

    /* Bisección BSOD KMODE en ndis.sys (2026-12-24): variantes por
     * #define, ver docs/FASE3-DRIVER-V0.md corrección 11.
     *  - OHF_BISECT_MINIMAL_HANDLERS: opcionales a NULL.
     *  - OHF_BISECT_ATTACH_ONLY: además sin OID de MAC (arriba). */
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
#if !defined(OHF_BISECT_MINIMAL_HANDLERS) && \
    !defined(OHF_BISECT_ATTACH_ONLY)
#define OHF_WITH_ALL_OPTIONAL 1
#endif
#if defined(OHF_WITH_ALL_OPTIONAL) || defined(OHF_BISECT_WITH_CANCELSEND)
    Characteristics.CancelSendNetBufferListsHandler =
        OhfCancelSendNetBufferLists;
#endif
#if defined(OHF_WITH_ALL_OPTIONAL) || defined(OHF_BISECT_WITH_OID)
    Characteristics.OidRequestHandler = OhfOidRequest;
    Characteristics.OidRequestCompleteHandler = OhfOidRequestComplete;
    Characteristics.CancelOidRequestHandler = OhfCancelOidRequest;
#endif
#if defined(OHF_WITH_ALL_OPTIONAL) || defined(OHF_BISECT_WITH_PNP_STATUS)
    Characteristics.DevicePnPEventNotifyHandler =
        OhfDevicePnPEventNotify;
    Characteristics.NetPnPEventHandler = OhfNetPnPEvent;
    Characteristics.StatusHandler = OhfStatus;
#endif
#if defined(OHF_WITH_ALL_OPTIONAL) || defined(OHF_BISECT_WITH_DIRECTOID)
    Characteristics.DirectOidRequestHandler = OhfDirectOidRequest;
    Characteristics.DirectOidRequestCompleteHandler =
        OhfDirectOidRequestComplete;
    Characteristics.CancelDirectOidRequestHandler =
        OhfCancelDirectOidRequest;
#endif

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
