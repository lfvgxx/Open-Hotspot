# Seguridad — checklist aplicado al driver y al servicio

Generado el 2026-12-26 aplicando la skill **security-and-hardening**
(agent-skills de Addy Osmani) al diseño actual de Open Hotspot. Es un
documento de revisión: no se tocó código. Los ítems marcados ⚠️ son
pendientes a verificar cuando se implemente cada pieza.

## Modelo de amenazas (resumen)

- **Activos**: la PC de Leo (un BSOD la tumba), su red doméstica, la clave
  del hotspot, las claves privadas de firma de prueba.
- **Fronteras de confianza**: clientes Wi-Fi del hotspot (no confiables),
  el upstream (internet/LAN), la app sin privilegios ↔ servicio SYSTEM,
  servicio ↔ driver kernel, artefactos de build ↔ PC de Leo.
- **Atacantes plausibles**: un cliente del hotspot intentando abusar de
  UPnP/DHCP/DNS; un proceso local sin privilegios intentando hablar con el
  driver o suplantar el servicio; un artefacto corrupto/sustituido.

## Driver kernel (`ohfilter.sys`)

- [x] Dispositivo de control restringido a SYSTEM/administradores
  (SDDL con `IoCreateDeviceSecure`).
- [x] IOCTLs `METHOD_BUFFERED` con estructuras fijas y protocolo versionado
  (`ohfilter_ioctl.h`): sin punteros de usuario en kernel.
- [x] Pass-through por defecto; sin servicio capturando, no modifica tráfico.
- [ ] ⚠️ Captura/inyección (fase B): validar longitudes de cada paquete y
  de cada buffer de inyección; colas acotadas con descarte, nunca
  crecimiento ilimitado en kernel; fail-open si el servicio muere.
- [ ] ⚠️ Drenar la lista de OIDs pendientes en Detach (riesgo anotado en la
  auditoría del 2026-12-25) y clonar siempre OIDs de protocolo/Direct
  (causa de los BSOD del 2026-12-24, ya corregida con patrón ndislwf).
- [ ] ⚠️ Ningún IOCTL nuevo sin revisar: quién puede llamarlo, qué valida,
  qué pasa con tamaños 0 o gigantes.

## Servicio (SYSTEM) e IPC

- [x] Named pipe con ACL SYSTEM+Administradores+usuario interactivo local;
  el cliente verifica que el servidor es SYSTEM o su propio usuario
  (anti-suplantación).
- [x] Contraseña del hotspot protegida con DPAPI (ámbito máquina) + ACL
  restrictiva en settings.json/clients.json.
- [ ] ⚠️ Todo input del IPC se valida como no confiable aunque venga de la
  app: la app corre sin privilegios y puede ser suplantada.
- [ ] ⚠️ Scripts PowerShell del servicio (WinNAT) con parámetros por
  entorno y scripts constantes, sin interpolación (ya así; mantenerlo).

## Red del hotspot (clientes no confiables)

- [x] **UPnP** (implementado 2026-12-28, `docs/UPNP.md`): anunciar solo
  en la interfaz del hotspot, jamás en el upstream; un cliente solo
  puede mapear puertos para sí mismo; leases con expiración y tope;
  puertos externos solo 1024–49151 (sin puertos del host); límite de
  mapeos por cliente y total; rechazos registrados. Pendiente de
  validar en hardware (T014).
- [x] **DHCP propio**: pool acotado, reservas solo del dueño, hostname
  (opción 12) tratado como texto no confiable, límite de clientes
  nuevos por minuto contra agotamiento del pool rotando chaddr
  (freno, no eliminación: falta ligadura con la MAC Ethernet real).
- [x] **DNS propio**: solo subred de clientes (origen fuera se
  descarta), ANY rechazado, límites por cliente y global, caché con
  límites, listas de bloqueo locales sin rutas UNC/dispositivo.
- [x] **NAT**: tablas con tamaño máximo y timeouts, cuota de mapeos
  por cliente, IPs contactadas acotadas por mapeo, MAC sembrada por
  DHCP autoritativa contra spoofing/ARP poison.

## Cadena de suministro y firma

- [x] Build oficial MSVC/WDK en GitHub Actions con versiones fijadas
  (ADR-0003); firma de prueba en la VM; `osslsigncode verify` obligatorio
  antes de entregar.
- [x] Claves privadas de firma solo en la VM, fuera del repo.
- [x] `.gitattributes` protege el INF firmado de la conversión CRLF.
- [ ] ⚠️ Antes de cada release: auditar dependencias NuGet y revisar el
  diff del artefacto (tamaño/hash esperados) antes de que Leo lo instale.
- [ ] ⚠️ Nunca commitear secretos: grep del diff antes de push.

## Privacidad

- [x] Historial de clientes local, sin telemetría ni envío a terceros.
- [ ] ⚠️ Retención del historial: definir cuánto se guarda y cómo se borra
  (fase 4, junto al control por cliente).
