# src/

Código de la aplicación (fase 1 en adelante), según la arquitectura de
[../docs/PLAN.md](../docs/PLAN.md):

- `OpenHotspot.Core/` — motor: AP Wi-Fi Direct legacy, ICS con
  reparación de estado residual, protocolo IPC (servidor y cliente),
  ajustes JSON con clave DPAPI en `%ProgramData%\OpenHotspot`, historial
  de clientes con fabricante/renombrar, diagnóstico estructurado,
  codificador QR propio y log a archivo.
- `OpenHotspot.Service/` — servicio Windows (LocalSystem) que aloja el
  motor elevado y atiende el pipe IPC; modo `--console` para depurar.
  Ver [../docs/FASE2-BLOQUE1.md](../docs/FASE2-BLOQUE1.md).
- `OpenHotspot.App/` — ventana WPF sin administrador (`asInvoker`):
  controla el servicio por IPC (QR, clientes con historial/renombrar,
  diagnóstico, tema claro/oscuro/sistema) y cae al modo directo elevado
  de la fase 1 si no hay servicio.
- `OpenHotspot.Cli/` — `ohctl`: `start`, `stop`, `status`, `clients`,
  `diagnostics`, `rename`, `qr`, `mode`, `dns`, `leases`, `reserve`,
  `unreserve` por IPC con fallback directo.

Modo «red propia» experimental (WinNAT + DHCP/DNS propios):
[../docs/FASE-RED-PROPIA.md](../docs/FASE-RED-PROPIA.md). Guía de
instalación del servicio y prueba de la fase 2:
[../docs/FASE2.md](../docs/FASE2.md) (detalle técnico del servicio/IPC
en [../docs/FASE2-BLOQUE1.md](../docs/FASE2-BLOQUE1.md)). Guía de
prueba del MVP: [../docs/FASE1.md](../docs/FASE1.md).
