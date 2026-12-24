# Open Hotspot

Aplicación propia para Windows que convierte el PC en un punto de acceso
Wi-Fi (hotspot): SSID y contraseña propios, compartir una conexión
(Wi-Fi, Ethernet, módem, VPN), gestionar clientes y controlar su red.

Proyecto clean-room: todo el código, los textos y el diseño son originales,
construidos sobre APIs públicas y documentadas de Windows (Wi-Fi Direct,
ICS, IPHLPAPI y, en fases posteriores, un driver NDIS propio).

## Estado

**Fase 1 — MVP.** App WPF + CLI sobre un motor común, pendiente de la
primera prueba completa en el PC de Leo. La fase 0 quedó cerrada el
2026-12-23: AP Wi-Fi Direct, ICS desde USB tethering y modo repetidor
Wi-Fi→Wi-Fi funcionan en su hardware
(resultados y lecciones en [docs/decisiones.md](docs/decisiones.md)).

- [x] Plan completo por fases: [docs/PLAN.md](docs/PLAN.md)
- [x] Fase 0: spikes A (AP), B (ICS) y C (inventario) — ver
      [docs/FASE0.md](docs/FASE0.md)
- [x] Fase 1: `OpenHotspot.Core` (motor AP + ICS con reparación de
      estado residual, diagnósticos y clientes por ARP),
      `OpenHotspot.App` (WPF) y `ohctl` (CLI) — guía en
      [docs/FASE1.md](docs/FASE1.md)
- [ ] Fase 2: DHCP/DNS propios con bloqueo e historial de clientes
- [ ] Fase 3: driver NDIS propio (NAT/firewall/límites por cliente)

## Estructura

```
Open Hotspot/
├─ OpenHotspot.sln            solución (Core + App + CLI + spikes)
├─ build.ps1                  compila todo en Release con un comando
├─ src/
│  ├─ OpenHotspot.Core/       motor del hotspot y de ICS
│  ├─ OpenHotspot.App/        ventana WPF
│  └─ OpenHotspot.Cli/        ohctl: start/stop/status/clients
├─ spikes/
│  ├─ SpikeA-WiFiDirect/      AP Wi-Fi Direct legacy en consola C#
│  └─ SpikeB-Ics/             compartir internet con ICS (INetSharingManager)
├─ scripts/
│  └─ inventario-adaptador.ps1  inventario de red/Wi-Fi (solo lectura)
└─ docs/
   ├─ PLAN.md                 plan completo por fases
   ├─ FASE0.md                guía de la fase 0
   ├─ FASE1.md                guía de prueba del MVP
   └─ decisiones.md           resultados y decisiones de los spikes
```

## Requisitos

- Windows 10 22H2 o Windows 11, x64, con adaptador Wi-Fi compatible
  con Wi-Fi Direct.
- SDK de .NET 10 para compilar.
- Permisos de administrador para ejecutar el hotspot (ICS los exige).

## Compilar y probar

Desde PowerShell, en esta carpeta:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Después ejecuta la app que imprime el script (pedirá UAC) y sigue
[docs/FASE1.md](docs/FASE1.md).
