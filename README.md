# Open Hotspot

Aplicación propia para Windows que convierte el PC en un punto de acceso
Wi-Fi (hotspot): SSID y contraseña propios, compartir una conexión
(Wi-Fi, Ethernet, módem, VPN), gestionar clientes y controlar su red.

Proyecto clean-room: todo el código, los textos y el diseño son originales,
construidos sobre APIs públicas y documentadas de Windows (Wi-Fi Direct,
ICS, IPHLPAPI y, en fases posteriores, un driver NDIS propio).

## Estado

**Fase 2 completa — servicio Windows + app sin administrador.** El MVP
de la fase 1 funcionó de maravilla en el PC de Leo. El motor vive en un
servicio Windows elevado (`OpenHotspot.Service`) controlado por IPC
local, con la clave protegida con DPAPI, historial de clientes con
renombrar, diagnóstico estructurado por severidad, QR de unión propio y
tema claro/oscuro/sistema. La app WPF ya no pide administrador
(controla el servicio; cerrar la ventana no apaga el hotspot; el modo
directo elevado queda como fallback si no hay servicio) y `ohctl`
opera por IPC con fallback directo. Guía de instalación y prueba paso
a paso en [docs/FASE2.md](docs/FASE2.md); detalle técnico del
servicio/IPC en [docs/FASE2-BLOQUE1.md](docs/FASE2-BLOQUE1.md).

**Modo «red propia» experimental**: DHCP/DNS propios (nombre de
dispositivo, reservas, bloqueo DNS) con WinNAT como NAT interino,
detrás de un selector de modo; ICS sigue siendo el modo estable por
defecto. Requiere Hyper-V (proveedor NetNat) y pasar las puertas de
prueba del spike D en el PC real. Guía en
[docs/FASE-RED-PROPIA.md](docs/FASE-RED-PROPIA.md); investigación en
[docs/SPIKE-D.md](docs/SPIKE-D.md). Ojo: el PC de Leo corre MiniOS
(Windows 10 Pro 19045 recortado, sin Hyper-V ni WinNAT), así que en
ese PC el modo WinNAT no puede arrancar y la vía de la red propia es
el driver de la fase 3.

**Fase 3 v0 en curso — driver NDIS propio pass-through.** Como los
productos comerciales de hotspot, Open Hotspot tendrá su propio
driver de filtro (`ohfilter.sys`, clean-room) para hacer el NAT sin
depender de ICS ni de WinNAT. La v0 solo cuenta paquetes/bytes por
adaptador y expone IOCTLs de versión/contadores/reset: no modifica
el tráfico, no hace NAT todavía y no toca el modo ICS. Incluye la
herramienta de prueba `ohfilterctl` y scripts idempotentes de
comprobar/instalar/desinstalar (test-signing + reinicio, Secure Boot
desactivado, fotos de red antes/después). Guía, riesgos y prueba
con puertas en [docs/FASE3-DRIVER-V0.md](docs/FASE3-DRIVER-V0.md).
Pendiente: probar la v0 en el PC de Leo; después, captura a
user-mode, NAT en el driver e integración con DHCP/DNS propios.

- [x] Plan completo por fases: [docs/PLAN.md](docs/PLAN.md)
- [x] Fase 0: spikes A (AP), B (ICS) y C (inventario) — ver
      [docs/FASE0.md](docs/FASE0.md)
- [x] Fase 1: `OpenHotspot.Core` (motor AP + ICS con reparación de
      estado residual, diagnósticos y clientes por ARP),
      `OpenHotspot.App` (WPF) y `ohctl` (CLI) — guía en
      [docs/FASE1.md](docs/FASE1.md)
- [x] Fase 2 bloque 1: servicio Windows + IPC, DPAPI, historial de
      clientes, diagnóstico y QR — guía en
      [docs/FASE2-BLOQUE1.md](docs/FASE2-BLOQUE1.md)
- [x] Fase 2 bloque 2: app WPF sin administrador por IPC (QR, clientes
      con historial/renombrar, diagnóstico, tema) y `ohctl` por IPC con
      fallback directo
- [x] Fase 2 bloque 3: guía completa [docs/FASE2.md](docs/FASE2.md) y
      scripts idempotentes de instalar/desinstalar el servicio
      (`scripts/instalar-servicio.ps1`, `scripts/desinstalar-servicio.ps1`)
- [x] DHCP/DNS propios con bloqueo, integrados como modo «red propia»
      experimental sobre WinNAT (spike D: ICS solo-NAT no soportado).
      Pendiente: prueba con puertas en el PC de Leo
      (docs/FASE-RED-PROPIA.md)
- [ ] Fase 3 v0: driver NDIS propio pass-through (`ohfilter.sys`,
      solo contadores + IOCTLs), `ohfilterctl` y scripts de
      instalación — guía en
      [docs/FASE3-DRIVER-V0.md](docs/FASE3-DRIVER-V0.md). Pendiente:
      prueba con puertas en el PC de Leo
- [ ] Fase 3 completa: NAT en el driver, integración DHCP/DNS
      propios, firewall/límites por cliente y firma real

## Estructura

```
Open Hotspot/
├─ OpenHotspot.sln            solución (Core + Service + App + CLI + spikes)
├─ build.ps1                  compila todo en Release con un comando
├─ src/
│  ├─ OpenHotspot.Core/       motor, IPC, DPAPI, clientes, QR, diagnóstico
│  ├─ OpenHotspot.Service/    servicio Windows (motor elevado + pipe IPC)
│  ├─ OpenHotspot.App/        ventana WPF
│  ├─ OpenHotspot.Cli/        ohctl: start/stop/status/clients/diagnostics/rename/qr
│  └─ OpenHotspot.FilterCtl/  ohfilterctl: version/counters/reset del driver
├─ driver/
│  └─ ohfilter/               ohfilter.sys (filtro NDIS v0) + INF + contrato IOCTL
├─ spikes/
│  ├─ SpikeA-WiFiDirect/      AP Wi-Fi Direct legacy en consola C#
│  └─ SpikeB-Ics/             compartir internet con ICS (INetSharingManager)
├─ scripts/
│  ├─ instalar-servicio.ps1    instala/actualiza el servicio (idempotente)
│  ├─ desinstalar-servicio.ps1 para y borra el servicio (no borra ajustes)
│  ├─ inventario-adaptador.ps1  inventario de red/Wi-Fi (solo lectura)
│  └─ driver/                  comprobar/instalar/desinstalar ohfilter.sys
└─ docs/
   ├─ PLAN.md                 plan completo por fases
   ├─ FASE0.md                guía de la fase 0
   ├─ FASE1.md                guía de prueba del MVP
   ├─ FASE2.md                guía fase 2: instalar servicio y probar
   ├─ FASE2-BLOQUE1.md        detalle técnico servicio/IPC/DPAPI/QR
   ├─ SPIKE-D.md              investigación: ICS solo-NAT vs WinNAT
   ├─ FASE-RED-PROPIA.md      modo red propia experimental (WinNAT+DHCP/DNS)
   ├─ FASE3-DRIVER-V0.md      driver propio v0: riesgos, instalación y prueba
   └─ decisiones.md           resultados y decisiones de los spikes
```

## Requisitos

- Windows 10 22H2 o Windows 11, x64, con adaptador Wi-Fi compatible
  con Wi-Fi Direct.
- SDK de .NET 10 para compilar.
- Permisos de administrador una sola vez para instalar el servicio (o
  para el modo directo sin servicio); con el servicio en marcha, la app
  y ohctl no los necesitan.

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
[docs/FASE2.md](docs/FASE2.md).
