# Especificación: Fase 3 — Driver estable, NAT propio y UPnP (NAT abierta en Xbox)

**Rama de feature**: `001-driver-nat-upnp`

**Creada**: 2026-12-26

**Estado**: En curso (Fases A y B cerradas el 2026-12-28 con prueba
en la PC de Leo: NAT propio navegando y Xbox con NAT abierta sin
UPnP; Fase C UPnP implementada esa noche, pendiente de prueba en
hardware T014)

**Entrada**: Plan por fases de Leo (docs/PLAN.md) + análisis de paridad
(docs/CONNECTIFY-DEEP-DIVE.md). Esta spec formaliza la fase 3 con Spec Kit;
no cambia el alcance ya decidido.

## Escenarios de usuario y pruebas *(obligatorio)*

### Historia 1 - Driver v0 estable instalado sin pantallazos (Prioridad: P1)

Leo instala el driver `ohfilter.sys` completo (pass-through con contadores)
en su PC MiniOS, el servicio arranca, `ohfilterctl version` responde, y la
PC sigue estable con el hotspot ICS funcionando como siempre. Puede
desinstalarlo limpio y volver al estado anterior.

**Por qué esta prioridad**: sin driver estable no hay NAT propio; y cada
pantallazo azul le cuesta a Leo un ciclo completo. Es la puerta de todo lo
demás.

**Prueba independiente**: subir la escalera de variantes
(min-oid → min-pnp → min-cancelsend → min-directoid → nomac → completo),
instalando cada una en su PC; cada variante carga RUNNING sin BSOD antes de
pasar a la siguiente.

**Escenarios de aceptación**:

1. **Dado** el paquete firmado de una variante, **cuando** Leo lo instala
   con el script, **entonces** el servicio `OpenHotspotFilter` queda
   RUNNING y el dispositivo de control responde a `ohfilterctl version`.
2. **Dado** el driver completo instalado, **cuando** Leo usa el hotspot en
   modo ICS durante una sesión normal, **entonces** no hay BSOD ni pérdida
   de conectividad, y los contadores TX/RX por adaptador avanzan.
3. **Dado** el driver instalado, **cuando** Leo lo desinstala, **entonces**
   no quedan servicio, bindings ni paquetes oemXX residuales que bloqueen
   una reinstalación limpia (con reinicio si Windows lo exige).

---

### Historia 2 - NAT propio en modo usuario sin ICS ni WinNAT (Prioridad: P1)

Leo activa el modo «red propia» y sus clientes navegan a través del NAT de
Open Hotspot: el driver captura paquetes del AP, el servicio hace NAT
(TCP/UDP/ICMP) e inyecta las respuestas. DHCP y DNS propios ya construidos
se conectan a este modo. Funciona en MiniOS.

**Por qué esta prioridad**: es el corazón de la fase 3 y la condición para
UPnP. Sin NAT propio seguimos atados a ICS (NAT estricta).

**Prueba independiente**: con el modo red propia activo y ICS apagado, un
cliente (el teléfono de Leo) obtiene IP del DHCP propio, resuelve DNS y
navega; al volver a modo ICS todo sigue como antes (rollback).

**Escenarios de aceptación**:

1. **Dado** el modo red propia activo, **cuando** un cliente se conecta al
   AP, **entonces** recibe IP del pool propio con su hostname (opción 12)
   visible en el historial.
2. **Dado** un cliente conectado, **cuando** navega por HTTP/HTTPS y usa
   apps con UDP, **entonces** el tráfico pasa por el NAT propio sin cortes
   perceptibles y las tablas de traducción expiran correctamente.
3. **Dado** cualquier fallo del motor NAT, **cuando** Leo vuelve al modo
   ICS, **entonces** el hotspot recupera el comportamiento de las fases
   0–2 sin reinstalar nada.

---

### Historia 3 - UPnP IGD: NAT abierta en la Xbox (Prioridad: P1)

La Xbox de Leo, conectada al hotspot en modo red propia, negocia puertos
por UPnP y su prueba de red reporta **NAT abierta** (hoy con ICS reporta
estricta). Este es el motivo original del proyecto.

**Por qué esta prioridad**: es el resultado que Leo quiere; la paridad con
Connectify es el medio (constitución, principio IV).

**Prueba independiente**: Xbox conectada al AP en modo red propia →
Configuración → Red → «Tipo de NAT: Abierta», y juego en línea/multijugador
funcionando.

**Escenarios de aceptación**:

1. **Dado** el modo red propia con UPnP activo, **cuando** la Xbox arranca
   y pide mapeos de puertos, **entonces** el servicio crea los mapeos
   (AddPortMapping) y los mantiene mientras la consola esté conectada.
2. **Dado** un mapeo UPnP activo, **cuando** llega tráfico entrante al
   puerto mapeado, **entonces** el NAT lo entrega al cliente correcto.
3. **Dado** que un cliente pide un mapeo para otro cliente o puertos
   privilegiados del host, **entonces** el servicio lo rechaza (ver
   checklist de seguridad en docs/SEGURIDAD.md).

### Casos borde

- ¿Qué pasa si el upstream cambia (cable ↔ Wi-Fi) con el NAT activo?
  Las tablas se invalidan y los clientes no quedan colgados.
- ¿Qué pasa si el servicio se cae con el driver capturando? El driver debe
  dejar pasar el tráfico (fail-open pass-through) o el hotspot muere con él.
- ¿Qué pasa al desinstalar el driver con OIDs pendientes? La lista de OIDs
  pendientes debe drenarse en Detach (riesgo anotado en la auditoría del
  2026-12-25).
- ¿Fragmentación IP / MTU del AP Wi-Fi Direct? El NAT debe manejar
  fragmentos o forzar MSS seguro.
- ¿Dos clientes piden el mismo puerto externo por UPnP? El segundo recibe
  conflicto (error 718) o puerto alternativo según la spec IGD.

## Requisitos *(obligatorio)*

### Requisitos funcionales

- **FR-001**: El driver MUST cargar y operar en MiniOS (Windows 10 Pro
  19045 sin Hyper-V/WinNAT) con test-signing.
- **FR-002**: El driver MUST ser pass-through seguro por defecto: sin
  servicio capturando, el tráfico fluye sin modificación.
- **FR-003**: El sistema MUST ofrecer captura e inyección de paquetes
  entre driver y servicio con colas acotadas (sin crecimiento ilimitado de
  memoria en kernel).
- **FR-004**: El servicio MUST implementar NAT IPv4 TCP/UDP/ICMP con tablas
  de traducción, timeouts y checksums correctos.
- **FR-005**: El modo red propia MUST integrar el DHCP y DNS propios ya
  construidos (hostname opción 12, bloqueo por hosts).
- **FR-006**: El servicio MUST exponer UPnP IGD (descubrimiento SSDP +
  AddPortMapping/DeletePortMapping/GetExternalIPAddress) solo en la red
  del hotspot, nunca en el upstream.
- **FR-007**: El usuario MUST poder volver al modo ICS en cualquier
  momento sin reinstalar (rollback, constitución principio II).
- **FR-008**: El dispositivo de control del driver MUST seguir restringido
  a SYSTEM/administradores; el IPC del servicio mantiene su ACL actual.
- **FR-009**: Cada variante del driver MUST verificarse offline (firma,
  INF, revisión de handlers contra la muestra ndislwf) antes de pedir a
  Leo que la instale.

### Entidades clave

- **Variante de driver**: build biseccionado (min-oid, min-pnp, …,
  completo) con un solo handler nuevo por escalón.
- **Tabla NAT**: mapeos (proto, IP:puerto interno ↔ puerto externo,
  destino, expiración).
- **Mapeo UPnP**: puerto externo → cliente:puerto interno, protocolo,
  descripción, lease.
- **Modo de red**: ICS (seguro) / red propia (experimental), con estado
  persistente para rollback.

## Criterios de éxito *(obligatorio)*

### Resultados medibles

- **SC-001**: Driver completo instalado en la PC de Leo sin BSOD durante
  instalación, uso normal del hotspot y desinstalación.
- **SC-002**: Cliente navega en modo red propia (DHCP+DNS+NAT propios) en
  MiniOS, sin ICS ni WinNAT.
- **SC-003**: La Xbox de Leo reporta «Tipo de NAT: Abierta» conectada al
  hotspot en modo red propia.
- **SC-004**: Volver a modo ICS restaura el comportamiento de fases 0–2
  sin pasos manuales extra.
- **SC-005**: Ningún ciclo de prueba le pide a Leo más de un bloque de
  comandos agrupado por variante.

## Supuestos

- Leo volvió a casa el 2026-12-27 y la escalera se completó el
  2026-12-28; la captura se implementó con su autorización expresa.
- El build oficial del driver sigue siendo MSVC/WDK en GitHub Actions con
  firma de prueba en la VM (ADR-0003).
- IPv6 queda fuera de esta fase (NAT64/PD es trabajo posterior).
- La UI no cambia en esta fase salvo el selector de modo ya existente
  (constitución principio III).
