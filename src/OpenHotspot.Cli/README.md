# OpenHotspot.Cli — `ohctl` (fase 1)

Control por consola de Open Hotspot, sin paquetes NuGet externos y sin
manifiesto de administrador: `status`, `clients` y `help` funcionan sin
elevar; `start`/`stop` lo comprueban en tiempo de ejecución y el motor
lanza un error accionable si falta elevación.

## Comandos

- `ohctl start [--ssid NOMBRE] [--pass CLAVE] [--upstream "Conexión"] [--force]`
  Usa los ajustes guardados como base (las opciones tienen prioridad),
  arranca el hotspot y se queda en primer plano hasta Enter, Ctrl+C o
  una petición de parada de otro proceso (`ohctl stop`). Imprime cambios
  de estado, avisos y clientes al conectarse. `--force` continúa aunque
  haya conflicto de subred.
- `ohctl stop` — pide la parada del hotspot en marcha y espera hasta
  15 s a que desaparezca el estado en tiempo de ejecución. Si no hay
  ninguno en marcha, lo indica y sale con código **1**.
- `ohctl status` — estado en marcha (de runtime-state) o detenido,
  conexiones disponibles y avisos de diagnóstico.
- `ohctl clients` — clientes conectados si el hotspot está activo; si
  no lo está, lo indica y sale con código **1**.
- `ohctl help` / `--help` — uso en español. Sin argumentos también
  muestra el uso, con código **2**.

## Códigos de salida

- `0` correcto
- `1` error de ejecución (`HotspotException` u otro), incluido
  `stop`/`clients` sin hotspot en marcha
- `2` uso incorrecto
