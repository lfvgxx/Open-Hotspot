# Paquetes firmados de prueba — driver ohfilter (fase 3, captura 0.2)

Paquete de prueba del driver NDIS `ohfilter.sys` 0.2 (pass-through +
captura apagada por defecto), compilado con MSVC/WDK en GitHub
Actions (commit `8b7fc5a`) y firmado con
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

La escalera de bisección se completó el 2026-12-28 (min-oid2, min-pnp,
min-cancelsend, min-directoid, nomac y full, todos RUNNING sin
pantallazos en el PC de pruebas). Al entrar en la fase de captura se
retiraron los defines de bisección y la variante min-oid2; queda un
solo paquete:

| Paquete | Qué es | Estado |
|---|---|---|
| `ohfilter-full-package.zip` | Driver 0.2 completo: pass-through + captura opcional apagada por defecto (`ohfilterctl capture`) | ⏳ Pendiente de prueba en la PC de Leo (el full 0.1 anterior cargó RUNNING el 2026-12-28) |

> **Rollback**: antes de desempaquetar, guarda una copia de tu
> `driver\packages\listos\package-full` actual (driver 0.1 probado)
> con otro nombre, p. ej. `package-full-0.1`. Si el 0.2 diera
> problemas, desinstálalo e instala ese.

## Cómo probar

```powershell
git pull
powershell -ExecutionPolicy Bypass -File .\driver\packages\desempaquetar.ps1
```

Eso deja la carpeta `package-full\` en `driver\packages\listos\`
(la raíz del proyecto queda limpia). Si ya hay un driver instalado,
desinstálalo antes con su `desinstalar-driver.ps1`. Para instalar el
0.2, en PowerShell como administrador:

```powershell
cd "D:\Programacion\Mis Proyectos\Open Hotspot"
powershell -ExecutionPolicy Bypass -File .\driver\packages\listos\package-full\instalar-driver.ps1 -RutaInf .\driver\packages\listos\package-full\ohfilter.inf
sc.exe query OpenHotspotFilter
```

Éxito = servicio **RUNNING**, red intacta y, tras compilar la
solución (`build.ps1`), `ohfilterctl version` anunciando captura y
`ohfilterctl capture --seconds 15` mostrando paquetes TX/RX mientras
generas tráfico. La captura va apagada por defecto: instalar el
driver sin correr `capture` no copia ningún paquete.

## Aviso de riesgo

Instalar sin clientes conectados al hotspot (puede haber un corte de
red de unos segundos al enlazar el filtro). Es un driver de prueba con
test-signing: el full 0.1 ya cargó estable en el PC de pruebas, pero
el código de captura es nuevo y corre en la ruta de datos; el primer
`ohfilterctl capture` es el momento de riesgo (en otro hardware
también podría dar pantallazo azul). Si pasa, anotar el código de
parada y desinstalar con `desinstalar-driver.ps1`. El modo ICS no se
toca en ningún paso.

## SHA-256 de los zip

| Archivo | Bytes | SHA-256 |
|---|---:|---|
| ohfilter-full-package.zip | 41.059 | `9349f860ca04d92a58c24178ea9f74de45a41f1d187af8539e0a25add328b7c3` |
