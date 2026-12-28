# Open Hotspot

Aplicación propia para Windows que convierte el PC en un punto de acceso
Wi-Fi (hotspot): SSID y contraseña propios, compartir una conexión
(Wi-Fi, Ethernet, módem, VPN), gestionar clientes y controlar su red.

Proyecto clean-room: todo el código, los textos y el diseño son originales,
construidos sobre APIs públicas y documentadas de Windows (Wi-Fi Direct,
ICS, IPHLPAPI y un driver NDIS propio). Repositorio público desde el
2026-12-28.

## Estado

**Fase 3 v0 completa — driver NDIS propio estable.** El driver de filtro
`ohfilter.sys` (clean-room, pass-through: cuenta paquetes/bytes por
adaptador y expone IOCTLs de versión/contadores/reset, sin modificar el
tráfico ni tocar el modo ICS) superó la escalera completa de bisección
el 2026-12-28 en el PC de pruebas (MiniOS, Windows 10 Pro 19045):
min-oid2 → min-pnp → min-cancelsend → min-directoid → nomac → **full**,
todos RUNNING sin pantallazos y con la red intacta. El handler OID es
copia exacta del boilerplate oficial ndislwf. Guía y riesgos en
[docs/FASE3-DRIVER-V0.md](docs/FASE3-DRIVER-V0.md); paquetes firmados de
prueba (test-signing) en [driver/packages/](driver/packages/README.md).

**Captura/inyección validadas** en la PC de Leo (2026-12-28) y
**motor NAT propio + integración captura → NAT → inyección
implementados** (driver 0.4 con consumo NAT, puerta NAT en el
servicio, escalera de prueba A en seco → B red propia), pendientes de
la prueba en hardware. Siguiente tras validar: UPnP IGD (meta: NAT
abierta en Xbox). Diseño en
[docs/INTEGRACION-NAT.md](docs/INTEGRACION-NAT.md); spec en
[specs/001-driver-nat-upnp/](specs/001-driver-nat-upnp/spec.md).

**Fases 1–2 completas — servicio Windows + app sin administrador.** El
motor vive en un servicio Windows elevado (`OpenHotspot.Service`)
controlado por IPC local, con la clave protegida con DPAPI, historial de
clientes con renombrar, diagnóstico estructurado por severidad, QR de
unión propio y tema claro/oscuro/sistema. La app WPF no pide
administrador (controla el servicio; cerrar la ventana no apaga el
hotspot; el modo directo elevado queda como fallback) y `ohctl` opera
por IPC con fallback directo. Guías históricas en
[docs/historico/FASE2.md](docs/historico/FASE2.md) y
[docs/historico/FASE2-BLOQUE1.md](docs/historico/FASE2-BLOQUE1.md).

**Modo «red propia» experimental**: DHCP/DNS propios (nombre de
dispositivo, reservas, bloqueo DNS) con NAT propio vía driver
ohfilter 0.4+ (sin Hyper-V/WinNAT, funciona en MiniOS) o WinNAT como
respaldo, detrás de un selector de modo; ICS sigue siendo el modo
estable por defecto y el rollback es un comando (`ohctl
rollback-ics`). Guía en [docs/INTEGRACION-NAT.md](docs/INTEGRACION-NAT.md).

- [x] Plan completo por fases: [docs/PLAN.md](docs/PLAN.md)
- [x] Fase 0: spikes de viabilidad — ver
      [docs/historico/FASE0.md](docs/historico/FASE0.md)
- [x] Fase 1: MVP (Core + App WPF + `ohctl`) — guía en
      [docs/historico/FASE1.md](docs/historico/FASE1.md)
- [x] Fase 2: servicio Windows + IPC + QR + historial + DPAPI
- [x] DHCP/DNS propios (modo «red propia» experimental sobre WinNAT)
- [x] Fase 3 v0: driver NDIS propio pass-through estable (full RUNNING
      el 2026-12-28)
- [ ] Fase 3 completa: captura/inyección ✓, NAT propio integrado
      (pendiente prueba en PC), UPnP IGD
- [ ] Fases 4–5: control por cliente, firewall/límites, instalador y
      firma oficial

## Estructura

```
Open Hotspot/
├─ OpenHotspot.sln            solución (Core + Service + App + CLI + FilterCtl)
├─ build.ps1                  compila todo en Release con un comando
├─ src/
│  ├─ OpenHotspot.Core/       motor, IPC, DPAPI, clientes, QR, diagnóstico
│  ├─ OpenHotspot.Service/    servicio Windows (motor elevado + pipe IPC)
│  ├─ OpenHotspot.App/        ventana WPF
│  ├─ OpenHotspot.Cli/        ohctl: start/stop/status/clients/diagnostics/rename/qr
│  └─ OpenHotspot.FilterCtl/  ohfilterctl: version/counters/reset del driver
├─ driver/
│  ├─ ohfilter/               ohfilter.sys (filtro NDIS v0) + INF + contrato IOCTL
│  ├─ packages/               paquetes firmados de prueba (test-signing)
│  └─ tools/                  build MSVC/WDK y generación de catálogo
├─ scripts/
│  ├─ instalar-servicio.ps1    instala/actualiza el servicio (idempotente)
│  ├─ desinstalar-servicio.ps1 para y borra el servicio (no borra ajustes)
│  ├─ inventario-adaptador.ps1  inventario de red/Wi-Fi (solo lectura)
│  └─ driver/                  comprobar/instalar/desinstalar ohfilter.sys
├─ specs/                     specs Spec Kit (001: driver, NAT y UPnP)
└─ docs/
   ├─ PLAN.md                 plan completo por fases
   ├─ FASE3-DRIVER-V0.md      driver propio v0: riesgos, instalación y prueba
   ├─ CONNECTIFY-DEEP-DIVE.md análisis clean-room de referencia
   ├─ adr/                    decisiones de arquitectura
   ├─ historico/              guías de fases cerradas (0, 1, 2, red propia)
   └─ decisiones.md           resultados y decisiones
```

## Requisitos

- Windows 10 22H2 o Windows 11, x64, con adaptador Wi-Fi compatible
  con Wi-Fi Direct.
- SDK de .NET 10 para compilar.
- Permisos de administrador una sola vez para instalar el servicio (o
  para el modo directo sin servicio); con el servicio en marcha, la app
  y ohctl no los necesitan.
- Para probar el driver: Secure Boot desactivado y test-signing
  activado (ver [driver/packages/](driver/packages/README.md)).

## Compilar y probar

Desde PowerShell, en esta carpeta:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Después instala el servicio una sola vez (PowerShell de administrador;
el script es idempotente y `build.ps1` imprime también los comandos
`sc.exe` equivalentes):

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\instalar-servicio.ps1
sc.exe query OpenHotspot
```

Y ejecuta la app que imprime `build.ps1`: ya no pide UAC y cerrar la
ventana no apaga el hotspot; si el servicio no está instalado, la
propia app explica cómo instalarlo u ofrece el modo directo como
administrador. Prueba completa paso a paso en
[docs/historico/FASE2.md](docs/historico/FASE2.md).
