# Paquetes firmados de prueba — driver ohfilter (fase 3, inyección 0.3)

Paquete de prueba del driver NDIS `ohfilter.sys` 0.3 (pass-through +
captura apagada por defecto + inyección a petición explícita),
compilado con MSVC/WDK en GitHub Actions (commit `f004b6c`) y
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

La escalera de bisección se completó el 2026-12-28 (min-oid2, min-pnp,
min-cancelsend, min-directoid, nomac y full, todos RUNNING sin
pantallazos en el PC de pruebas) y la captura del 0.2 se validó ese
mismo día en la PC de Leo (200 paquetes TX/RX, 0 descartados). Queda
un solo paquete:

| Paquete | Qué es | Estado |
|---|---|---|
| `ohfilter-full-package.zip` | Driver 0.3 completo: pass-through + captura opcional apagada por defecto + inyección (`ohfilterctl capture` / `inject-test`) | ⏳ Pendiente de prueba en la PC de Leo (el 0.2 con captura se validó el 2026-12-28) |

> **Rollback**: antes de desempaquetar, guarda una copia de tu
> `driver\packages\listos\package-full` actual (driver 0.2 probado)
> con otro nombre, p. ej. `package-full-0.2`. Si el 0.3 diera
> problemas, desinstálalo e instala ese.

## Cómo probar

```powershell
git pull
powershell -ExecutionPolicy Bypass -File .\driver\packages\desempaquetar.ps1
```

Eso deja la carpeta `package-full\` en `driver\packages\listos\`
(la raíz del proyecto queda limpia). Si ya hay un driver instalado,
desinstálalo antes con su `desinstalar-driver.ps1`. Para instalar el
0.3, en PowerShell como administrador:

```powershell
cd "D:\Programacion\Mis Proyectos\Open Hotspot"
powershell -ExecutionPolicy Bypass -File .\driver\packages\listos\package-full\instalar-driver.ps1 -RutaInf .\driver\packages\listos\package-full\ohfilter.inf
sc.exe query OpenHotspotFilter
```

Éxito = servicio **RUNNING**, red intacta y, tras compilar la
solución (`build.ps1`; para el servicio `OpenHotspot` antes si el
hotspot está en marcha, porque bloquea la DLL), `ohfilterctl
version` anunciando captura e inyección y `ohfilterctl inject-test`
verificando en captura el ARP saliente y la trama 0x88B5 entrante.
La captura va apagada por defecto y nada se inyecta sin pedirlo:
instalar el driver sin correr `capture`/`inject-test` ejercita casi
solo el camino 0.2 ya probado.

## Aviso de riesgo

Instalar sin clientes conectados al hotspot (puede haber un corte de
red de unos segundos al enlazar el filtro). Es un driver de prueba con
test-signing: el 0.2 con captura ya se validó en el PC de pruebas,
pero el código de inyección es nuevo (origina NBLs propios y toca
SendComplete/Return); el primer `ohfilterctl inject-test` es el
momento de riesgo (en otro hardware también podría dar pantallazo
azul). Si pasa, anotar el código de parada, desinstalar con
`desinstalar-driver.ps1` y volver al paquete 0.2 guardado. El modo
ICS no se toca en ningún paso.

## SHA-256 de los zip

| Archivo | Bytes | SHA-256 |
|---|---:|---|
| ohfilter-full-package.zip | 42.109 | `5990ec0e33d2fa906fc6b6a135df97c69eb9bb23f542f1e6d8f6395f98976632` |
