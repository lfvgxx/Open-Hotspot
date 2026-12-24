# src/

Código de la aplicación (fase 1 en adelante), según la arquitectura de
[../docs/PLAN.md](../docs/PLAN.md):

- `OpenHotspot.Core/` — motor: AP Wi-Fi Direct legacy, ICS con
  reparación de estado residual, diagnósticos (conflicto de subred,
  driver LWF ajeno), clientes por tabla ARP, ajustes JSON en
  `%ProgramData%\OpenHotspot` y log a archivo.
- `OpenHotspot.App/` — ventana WPF. En el MVP corre elevada
  (`requireAdministrator`); el servicio + IPC para una UI sin admin es
  un refinamiento posterior.
- `OpenHotspot.Cli/` — `ohctl`: `start`, `stop`, `status`, `clients`
  sobre el mismo Core.

Guía de prueba del MVP: [../docs/FASE1.md](../docs/FASE1.md).
