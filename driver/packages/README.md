# Paquetes firmados de prueba — driver ohfilter (0.5, auditoría externa Fase 1)

Paquete de prueba del driver NDIS `ohfilter.sys` 0.5 (pass-through +
captura/consumo NAT apagados por defecto + inyección a petición
explícita), compilado con MSVC/WDK en GitHub Actions (commit
`31c39d6`, run `52433074812` en verde) y firmado con
**test-signing**. Solo carga en un PC con Secure Boot desactivado y
test-signing activado. No es build de distribución: la firma oficial
es de la fase 5.

El 0.5 corrige la Fase 1 (solo driver) de la auditoría externa del
2026-12-28: C-01 (pool NBL de inyección con `ContextSize` reservado
de verdad), M-13 (`READ_CAPTURE` troceado, sin copiar 1 MiB con el
spinlock global), M-14 (validación del rango de puertos de
`SET_CONSUME` sin desbordamiento), B-05 (referencias a adaptadores
retenidas hasta publicar el consumo), B-06 (cancelación del OID
interno de MAC al vencer y en Detach), B-08 parcial (recurso de
versión 0.5.0.0 en el `.sys`; el `DriverVer` del INF no se toca
para no invalidar el catálogo) y B-13 (`.gitattributes` protege el
INF real). Mismo protocolo IOCTL v1 y mismas capacidades que el 0.4.
Detalle en `docs/AUDITORIA-2026-12-28.md`.

Cada paquete contiene: `ohfilter.sys` firmado, `ohfilter.inf`,
`ohfilter.cat`, los certificados públicos de prueba (`ohfilter.cer`,
`ohfilter-leaf.cer`) y los scripts `instalar-driver.ps1` /
`desinstalar-driver.ps1`. Sin claves privadas.

> Los `.zip` van codificados en base64 (`.zip.b64`) porque la
> herramienta de subida no acepta binarios. El script
> `desempaquetar.ps1` los decodifica, verifica su SHA-256 y los
> descomprime en `driver\packages\listos\`, sin ensuciar la raíz del
> proyecto ni dejar `.zip` sueltos. La carpeta `listos\` está en
> `.gitignore`: lo extraído no se sube al repo.

## Paquete vigente

| Paquete | Qué es | Estado |
|---|---|---|
| `ohfilter-full-package.zip` | Driver 0.5 completo: pass-through + captura/consumo NAT apagados por defecto + inyección (`ohfilterctl capture` / `inject-test` / `nat-dry-run`), con las correcciones de la Fase 1 | ⏳ Pendiente de prueba en la PC de Leo (0.4 validado el 2026-12-28 con red propia, NAT y Xbox) |

> **Rollback**: antes de desempaquetar, guarda una copia de tu
> `driver\packages\listos\package-full` actual (driver 0.4 probado)
> con otro nombre, p. ej. `package-full-0.4`. Si el 0.5 diera
> problemas, desinstálalo e instala ese.

## Única ruta vigente y cuarentena de artefactos viejos (B-09)

La **única** ruta de paquete del driver es esta carpeta:
`ohfilter-full-package.zip.b64` versionado aquí, desempaquetado en
`driver\packages\listos\package-full\` (ignorado por git, igual que
cualquier rollback guardado al lado, p. ej. `package-full-0.4`).

Inventario a 2026-12-28 (auditoría, fase 4): en el repo **ya no
existen** `driver/ohfilter/package/`, `driver/ohfilter-min/` ni
`driver/ohfilter/ohfilter.inf.txt`, y no hay ningún `.sys`/`.cat`/
`.cer` suelto bajo `driver/`; solo quedan referencias históricas en
`docs/` (FASE3-DRIVER-V0, DRIVER-TOOLCHAIN, decisiones) y en
`driver/README.md`. Si esas rutas reaparecen en un PC son copias
locales viejas no versionadas: están en cuarentena en `.gitignore`
(no se suben) y **no hay que instalar desde ahí**; tampoco hace
falta borrarlas para trabajar, y un rollback local no se toca.

Versiones (B-08): user-mode unificado en `0.5.0`
(`Directory.Build.props` de la raíz, única fuente; Core ya no sale
`1.0.0.0`), recurso del `.sys` en `0.5.0.0` (`ohfilter.rc`). El
`DriverVer` del INF sigue en `12/24/2026,0.1.0.0` a propósito:
cambiarlo invalida el catálogo firmado `ohfilter.cat`; solo se
actualiza al regenerar el paquete completo con catálogo nuevo.

## Cómo probar

```powershell
git pull
powershell -ExecutionPolicy Bypass -File .\driver\packages\desempaquetar.ps1
```

Eso deja la carpeta `package-full\` en `driver\packages\listos\`
(la raíz del proyecto queda limpia). Si ya hay un driver instalado,
desinstálalo antes con su `desinstalar-driver.ps1`. Para instalar el
0.5, en PowerShell como administrador:

```powershell
cd "D:\Programacion\Mis Proyectos\Open Hotspot"
powershell -ExecutionPolicy Bypass -File .\driver\packages\listos\package-full\instalar-driver.ps1 -RutaInf .\driver\packages\listos\package-full\ohfilter.inf
sc.exe query OpenHotspotFilter
```

Éxito = servicio **RUNNING**, red intacta y, tras compilar la
solución (`build.ps1`; para el servicio `OpenHotspot` antes si el
hotspot está en marcha, porque bloquea la DLL), `ohfilterctl
version` anunciando driver **0.5** con captura, inyección y consumo
NAT, e `ohfilterctl inject-test` verificando inyección en las dos
direcciones. Captura y consumo van apagados por defecto: instalar el
0.5 sin activar red propia ejercita casi solo el camino ya probado;
el consumo se ejercita al activar el modo red propia.

## Aviso de riesgo

Instalar sin clientes conectados al hotspot (puede haber un corte de
red de unos segundos al enlazar el filtro). Es un driver de prueba
con test-signing y código kernel nuevo en las rutas corregidas
(pool de inyección, lectura de captura, publicación de consumo,
cancelación de OID en Detach): el riesgo de pantallazo azul no es
cero, aunque cada cambio es pequeño y el 0.4 ya cargaba y trabajaba
en este PC. Si diera pantallazo, anotar el código de parada,
desinstalar con `desinstalar-driver.ps1` y volver al paquete 0.4
guardado (`package-full-0.4`). El modo ICS no se toca en ningún paso
y `ohctl rollback-ics` sigue siendo la salida en un comando.

## SHA-256 de los zip

| Archivo | Bytes | SHA-256 |
|---|---:|---|
| ohfilter-full-package.zip | 47.686 | `ecb18b65431876e487c6dd8b68b0ba20b3ee1ff55ea053630dc1beb547a86597` |
