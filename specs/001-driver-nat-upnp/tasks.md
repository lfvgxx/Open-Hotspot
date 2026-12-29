---
description: "Tareas de la fase 3: driver estable, NAT propio y UPnP"
---

# Tareas: Fase 3 — Driver estable, NAT propio y UPnP

**Entrada**: `specs/001-driver-nat-upnp/spec.md` y `plan.md`
**Organización**: por historia de usuario, en orden de dependencia.
Cada tarea deja el sistema funcionando (ICS siempre disponible).

## Fase A: Historia 1 — Driver v0 estable (P1) 🎯

**Meta**: driver completo pass-through instalado sin BSOD en la PC de Leo.

- [x] T001 Descargar el artefacto de GitHub Actions (commit 5b26393),
  firmar/empaquetar `ohfilter-min-oid` en la VM y verificar firma con
  `osslsigncode verify`. *Aceptación*: paquete listo + bloque único de
  comandos para Leo. *Depende de*: regreso de Leo a casa.
- [x] T002 Probar `min-oid` en la PC de Leo. *Aceptación*: servicio
  RUNNING, `ohfilterctl version` responde, sin BSOD.
- [x] T003 Subir la escalera: `min-pnp` → `min-cancelsend` →
  `min-directoid`, una variante por ciclo. *Aceptación*: cada una RUNNING
  sin BSOD antes de la siguiente.
- [x] T004 Probar `nomac` y luego el driver completo con contadores.
  *Aceptación*: RUNNING, contadores TX/RX avanzan con tráfico real, ICS
  sigue funcionando con el driver instalado.
- [x] T005 Verificar desinstalación limpia y reinstalación.
  *Aceptación*: sin residuos que bloqueen; documentar pasos exactos.
- [x] T006 Limpiar el comentario obsoleto (~línea 766 de ohfilter.c) y
  revisar el drenaje de OIDs pendientes en Detach. *Aceptación*: revisión
  offline registrada; sin cambio de comportamiento.

**Checkpoint A**: driver v0 cerrado el 2026-12-28 (escalera completa:
min-oid2 → min-pnp → min-cancelsend → min-directoid → nomac → full,
todos RUNNING sin BSOD en el MiniOS de Leo; handler OID corregido
al boilerplate ndislwf, RequestHandle preservado). T001–T006
hechas esa fecha. Leo autorizó seguir con la captura.

## Fase B: Historia 2 — Captura/inyección + NAT propio (P1)

**Meta**: clientes navegando por NAT propio en MiniOS, rollback a ICS.

- [x] T007 Diseñar el contrato captura/inyección (IOCTLs, formato de
  paquete, colas acotadas, fail-open sin servicio). *Aceptación*:
  contrato en `driver/ohfilter/` + espejo C#; revisión de seguridad.
  Hecha 2026-12-28: `docs/CAPTURA-INYECCION.md` + IOCTLs 0x803/0x804
  en `ohfilter_ioctl.h` y espejo en `OpenHotspot.FilterCtl`
  (inyección diseñada, función 0x805 reservada, sin implementar).
- [x] T008 Implementar captura/inyección en el driver como variante nueva
  de la escalera. *Aceptación*: paquetes llegan al servicio y vuelven sin
  alterar el tráfico cuando el servicio no procesa (pass-through).
  Escalón 1 (captura) implementado 2026-12-28 en el driver 0.2 y
  **validado en la PC de Leo el 2026-12-28**: `capture` mostró 200
  paquetes TX/RX reales, 0 descartados, 1 truncado con bandera
  correcta, sin BSOD. Escalón 2 (inyección) implementado 2026-12-28
  en el driver 0.3: IOCTL 0x805 una trama por llamada, pool NBL
  propio por adaptador, `ohfilterctl inject-test` que se verifica
  con la captura; **validado en la PC de Leo el 2026-12-28**
  («Inyección verificada», inyectados 2, fallidos 0, sin BSOD).
  T008 cerrada esa fecha.
- [x] T009 Motor NAT en el servicio: tablas TCP/UDP/ICMP, puertos,
  checksums, timeouts RFC 4787. *Aceptación*: tests sintéticos en VM
  (como los 157 de DHCP/DNS) en verde. Escalón 1 hecho 2026-12-28:
  biblioteca pura `src/OpenHotspot.Nat` (NAPT TCP/UDP/ICMP echo,
  mapeo endpoint-independent, filtrado dependiente de dirección,
  hairpinning, fragmentos descartados contados) con 68 tests
  sintéticos en verde en la VM; diseño en `docs/NAT.md`. Aún sin
  conectar a captura/inyección ni al servicio: esa integración va
  con T010/T011.
- [x] T010 Conectar DHCP/DNS propios al modo red propia sobre el NAT nuevo
  (sustituye la ruta WinNAT en MiniOS). *Aceptación*: cliente obtiene IP,
  hostname visible, DNS resuelve. Integración implementada 2026-12-28:
  consumo NAT en el driver 0.4 (sin él la pila respondería RST/ICMP a
  las respuestas NAT), router de tramas puro + puerta NAT en el
  servicio, rango de puertos dedicado 32768–49151, RSC desactivado
  durante la sesión, `ohfilterctl nat-dry-run` (escalón A en seco),
  `ohctl nat` y `ohctl rollback-ics`; 90 tests sintéticos en verde.
  Diseño y escalera en `docs/INTEGRACION-NAT.md`. **Validada en la
  PC de Leo el 2026-12-28** (escalón B: teléfono con concesión de
  nuestro DHCP, 51 mapeos, 965 sal / 1023 ent traducidos e
  inyectados sin fallos, captura perdida 0, DNS propio 46 consultas;
  Xbox con NAT abierta tres veces seguidas sin UPnP aún).
- [x] T011 Prueba real en la PC de Leo: teléfono navegando en modo red
  propia + vuelta a ICS. *Aceptación*: SC-002 y SC-004 de la spec.
  Escalón A validado (477 en seco, 22 mapeos, 0 pérdidas) y escalón
  B validado el 2026-12-28 tras corregir `timeBeginPeriod` y el
  OFFER DHCP por la interfaz equivocada (ver
  `docs/INTEGRACION-NAT.md`). Con la Xbox: 255 mapeos creados,
  4549 sal / 4847 ent, captura perdida 0, **NAT abierta tres veces
  seguidas** por el mapeo endpoint-independent, antes de UPnP.

**Checkpoint B**: NAT propio verificado el 2026-12-28, NAT abierta en
la Xbox incluida. Leo autorizó seguir con UPnP esa misma noche.

## Fase C: Historia 3 — UPnP IGD y NAT abierta (P1)

**Meta**: la Xbox de Leo reporta NAT abierta.

- [x] T012 SSDP + descripción IGD solo en la interfaz del hotspot.
  *Aceptación*: la Xbox descubre el gateway; nada se anuncia en upstream.
  Implementada 2026-12-28: proyecto `src/OpenHotspot.Upnp`, SSDP atado
  a la IP gateway con multicast solo por el downstream, descripción
  XML + SCPD por HTTP en `gateway:5000`, NOTIFY alive/byebye, reglas
  de firewall acotadas. Diseño en `docs/UPNP.md`. Falta que la Xbox
  lo descubra en hardware (T014).
- [x] T013 AddPortMapping/DeletePortMapping/GetExternalIPAddress con las
  reglas de seguridad de `docs/SEGURIDAD.md` (solo mapeos para sí mismo,
  leases, sin puertos del host). *Aceptación*: tests sintéticos + rechazo
  de mapeos abusivos. Implementada 2026-12-28 con GetSpecific/
  GetGeneric/GetStatusInfo/GetNATRSIPStatus, mapeos explícitos en el
  motor NAT (bypass de filtrado, lease, conflicto 718) y rango de
  consumo del driver ensanchado en caliente para puertos bajos
  (Xbox 3074) sin tocar el driver. 39 tests UPnP en verde.
- [ ] T014 Prueba real con la Xbox de Leo. *Aceptación*: SC-003, «Tipo de
  NAT: Abierta» y multijugador funcionando. La NAT abierta ya se vio
  sin UPnP el 2026-12-28. Primera prueba con UPnP esa noche: la
  consola descubrió el IGD y creó `UDP 3074` sin rechazos ni aviso
  de UPnP incorrecto, pero dio **estricta tres veces**. Revisión de
  código sin regresión propia encontrada (filtrado explícito más
  abierto que el dinámico, ciclo borrar/recrear probado; causa
  probable: doble NAT superior / IP externa privada anunciada).
  Interruptor `ohctl upnp on|off` persistente y en caliente añadido
  a petición de Leo para la comparación A/B en la misma sesión que
  decide la causa; procedimiento en `docs/UPNP.md`. T014 se cierra
  con el resultado A/B y multijugador funcionando.

**Checkpoint C**: fase 3 cerrada. Siguiente: control por cliente (fase 4).

## Notas

- [P] = paralelizable; aquí casi todo es secuencial por la escalera del
  driver y porque Leo prueba en su única PC.
- Ninguna tarea toca la UI más allá del selector de modo existente.
- Cada instalación en la PC de Leo sigue la constitución VI: verificación
  offline previa, riesgo declarado, recuperación documentada.
