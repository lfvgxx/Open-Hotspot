# OpenHotspot.App — interfaz WPF (fase 1)

Ventana principal de Open Hotspot: SSID, clave (mostrar/ocultar y botón
«Generar»), selector de conexión a compartir, botón Iniciar/Detener,
estado, avisos de diagnóstico, lista de clientes (refresco cada 3 s
mientras está activo) y ubicación del registro de actividad.

Code-behind directo contra `OpenHotspot.Core.HotspotEngine`, sin
frameworks externos ni paquetes NuGet. Textos e interfaz originales en
español.

## Decisiones y limitaciones de esta fase

- **Administrador (temporal):** `app.manifest` pide
  `requireAdministrator` porque en la fase 1 el motor configura ICS y el
  adaptador Wi-Fi Direct desde el propio proceso. El refinamiento
  posterior es un servicio de Windows + IPC, para que la interfaz corra
  sin elevación.
- **Cerrar con el hotspot activo:** la ventana lo detiene limpiamente
  antes de cerrarse, sin preguntar, para no dejar ICS a medias. Los
  ajustes se guardan al iniciar el hotspot y al cerrar.
- **Código QR de unión: pendiente.** Generarlo bien requiere una
  librería QR y en esta fase no se usan paquetes NuGet externos; no se
  incluye una implementación casera dudosa. La ventana lo indica con una
  nota discreta.
- **Arranque automático:** si `AutoStartHotspot` está activado en los
  ajustes (casilla en la ventana), el hotspot se inicia al abrir la
  aplicación.
- Si `ListConnections()` falla (p. ej. sin elevación o ICS no
  disponible), el mensaje se muestra en el área de avisos; la ventana no
  se cierra ni crashea.
