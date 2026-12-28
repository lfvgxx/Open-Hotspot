# OpenHotspot.FilterCtl — `ohfilterctl`

Herramienta de consola en modo usuario para probar el driver NDIS
propio `ohfilter.sys` (fase 3, *pass-through* + captura opcional
apagada por defecto: el driver cuenta paquetes/bytes por adaptador
y, solo si se lo pides, copia paquetes a una cola; nunca modifica
el tráfico y aún no hace NAT). Habla con el dispositivo de control `\\.\OpenHotspotFilter`
por P/Invoke a `CreateFile`/`DeviceIoControl`, sin paquetes NuGet.

```powershell
# PowerShell como administrador (el ACL del dispositivo lo exige)
.\ohfilterctl.exe version
.\ohfilterctl.exe counters
.\ohfilterctl.exe counters --watch 2   # tasas TX/RX, Ctrl+C para salir
.\ohfilterctl.exe reset
.\ohfilterctl.exe capture                     # captura 10 s, máx. 200 paquetes
.\ohfilterctl.exe capture --seconds 15 --max 100
```

- `version`: versión del driver, versión del protocolo IOCTL y modo.
- `counters`: tabla por adaptador (id, nombre, estado, paquetes y
  bytes TX/RX acumulativos) con fila de totales; `--watch N` refresca
  cada N segundos y añade tasas TX/s y RX/s.
- `reset`: pone a cero los contadores de todos los adaptadores (v0 no
  tiene reset por adaptador) y muestra la tabla resultante.
- `capture`: enciende la captura del driver 0.2, imprime un resumen
  por paquete (dirección, adaptador, MACs, IP, TCP/UDP/ICMP/ARP) y
  apaga al terminar (tiempo, `--max` o Ctrl+C). Genera tráfico
  mientras captura. Al final muestra capturados/descartados/
  truncados del driver. Si el proceso muere sin apagar, el driver
  apaga la captura solo al cerrarse el último handle.

Errores accionables en español: driver no instalado/no cargado (con
los comandos para comprobar e instalar), acceso denegado (falta
administrador) y versión de protocolo incompatible. Códigos de salida
como `ohctl`: 0 correcto, 1 error de ejecución, 2 uso incorrecto.

Sin manifiesto de administrador a propósito, igual que `ohctl`: si
falta elevación, la herramienta lo explica en vez de elevar en
silencio.

El contrato IOCTL (códigos, estructuras y versionado) está
documentado en la cabecera de `Contract.cs`, en
[../../docs/CAPTURA-INYECCION.md](../../docs/CAPTURA-INYECCION.md)
y en [../../docs/FASE3-DRIVER-V0.md](../../docs/FASE3-DRIVER-V0.md);
debe coincidir exactamente con `driver/ohfilter/ohfilter_ioctl.h`.
Instalación y prueba del driver:
[../../scripts/driver/](../../scripts/driver/) y la guía de la fase.
