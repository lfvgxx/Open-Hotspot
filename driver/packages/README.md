# Paquetes firmados de prueba — driver ohfilter (fase 3, consumo NAT 0.4)

Paquete de prueba del driver NDIS `ohfilter.sys` 0.4 (pass-through +
captura/consumo NAT apagados por defecto + inyección a petición
explícita), compilado con MSVC/WDK en GitHub Actions (commit
`3580252`, run en verde) y
firmado con
**test-signing**. Solo cargan en un PC con Secure Boot desactivado y
test-signing activado. No son builds de distribución: la firma oficial
es de la fase 5.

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

La escalera de bisección se completó el 2026-12-28 y captura (0.2) e
inyección (0.3, «Inyección verificada») se validaron ese mismo día en
la PC de Leo sin pantallazos. El 0.4 añade el consumo NAT de la
integración captura → NAT → inyección (`docs/INTEGRACION-NAT.md`).
Queda un solo paquete:

| Paquete | Qué es | Estado |
|---|---|---|
| `ohfilter-full-package.zip` | Driver 0.4 completo: pass-through + captura/consumo NAT apagados por defecto + inyección (`ohfilterctl capture` / `inject-test` / `nat-dry-run`) | ⏳ Pendiente de prueba en la PC de Leo (0.2 captura y 0.3 inyección validados el 2026-12-28) |

> **Rollback**: antes de desempaquetar, guarda una copia de tu
> `driver\packages\listos\package-full` actual (driver 0.3 probado)
> con otro nombre, p. ej. `package-full-0.3`. Si el 0.4 diera
> problemas, desinstálalo e instala ese.

## Cómo probar

```powershell
git pull
powershell -ExecutionPolicy Bypass -File .\driver\packages\desempaquetar.ps1
```

Eso deja la carpeta `package-full\` en `driver\packages\listos\`
(la raíz del proyecto queda limpia). Si ya hay un driver instalado,
desinstálalo antes con su `desinstalar-driver.ps1`. Para instalar el
0.4, en PowerShell como administrador:

```powershell
cd "D:\Programacion\Mis Proyectos\Open Hotspot"
powershell -ExecutionPolicy Bypass -File .\driver\packages\listos\package-full\instalar-driver.ps1 -RutaInf .\driver\packages\listos\package-full\ohfilter.inf
sc.exe query OpenHotspotFilter
```

Éxito = servicio **RUNNING**, red intacta y, tras compilar la
solución (`build.ps1`; para el servicio `OpenHotspot` antes si el
hotspot está en marcha, porque bloquea la DLL), `ohfilterctl
version` anunciando captura, inyección y consumo NAT. Escalera de
prueba de la integración (A en seco con ICS → B red propia) en
`docs/INTEGRACION-NAT.md`. Captura y consumo van apagados por
defecto: instalar el 0.4 sin activar red propia ejercita casi solo
el camino 0.3 ya probado.

## Aviso de riesgo

Instalar sin clientes conectados al hotspot (puede haber un corte de
red de unos segundos al enlazar el filtro). Es un driver de prueba con
test-signing: captura (0.2) e inyección (0.3) ya se validaron en el
PC de pruebas; el código nuevo del 0.4 es el consumo en Receive
(parseo de cabeceras y separación de cadenas), que solo se ejercita
al activar el modo red propia (escalón B), no al instalar ni en el
escalón A en seco. Si diera pantallazo azul, anotar el código de
parada, desinstalar con `desinstalar-driver.ps1` y volver al paquete
0.3 guardado. El modo ICS no se toca en ningún paso.

## SHA-256 de los zip

| Archivo | Bytes | SHA-256 |
|---|---:|---|
| ohfilter-full-package.zip | 44.965 | `b251258bdf3b032e81aeb6605eff5baeafbe4d4cf64c1f5e1a3f7934999265eb` |
