# Open Hotspot - desempaqueta los paquetes firmados de prueba del driver ohfilter.
# Decodifica los .zip.b64 de esta carpeta, verifica su SHA-256 y los
# descomprime en driver\packages\listos\ (quedan las carpetas
# package-full y package-min-oid2, sin ensuciar la raiz del proyecto
# ni dejar .zip sueltos). Idempotente: se puede correr dos veces.
# No instala nada: solo deja los paquetes listos para probar.
# Ver driver\packages\README.md para el aviso de riesgo.

$ErrorActionPreference = 'Stop'

$paquetes = @(
    @{ Zip = 'ohfilter-full-package.zip';     Sha256 = '949279ffd90d404d6984beb8a60c0ebebb5fe78f6174d96f008ed7f65a0192ea' }
    @{ Zip = 'ohfilter-min-oid2-package.zip'; Sha256 = '7752d3017fe59e3000bc525aa812f5009ffd436215acf85cecd0d4cd0c40e31d' }
)

$aqui = $PSScriptRoot
$listos = Join-Path $aqui 'listos'
if (-not (Test-Path $listos)) { New-Item -ItemType Directory -Path $listos | Out-Null }

foreach ($p in $paquetes) {
    $b64 = Join-Path $aqui ($p.Zip + '.b64')
    if (-not (Test-Path $b64)) { throw "Falta $b64 (haz git pull primero)" }

    $bytes = [Convert]::FromBase64String((Get-Content $b64 -Raw))
    $sha = [BitConverter]::ToString(
        [Security.Cryptography.SHA256]::Create().ComputeHash($bytes)
    ).Replace('-', '').ToLowerInvariant()
    if ($sha -ne $p.Sha256) {
        throw "SHA-256 no coincide en $($p.Zip): $sha (esperado $($p.Sha256)). No se desempaqueta."
    }

    $zip = Join-Path $listos $p.Zip
    try {
        [IO.File]::WriteAllBytes($zip, $bytes)
        Expand-Archive -Path $zip -DestinationPath $listos -Force
    }
    finally {
        if (Test-Path $zip) { Remove-Item $zip -Force }
    }
    Write-Host "OK $($p.Zip) -> driver\packages\listos\package-* (SHA-256 verificado, sin .zip suelto)"
}

Write-Host ''
Write-Host 'Paquetes listos en driver\packages\listos\ (full vigente + min-oid2 de referencia).'
Write-Host 'Ver driver\packages\README.md (aviso de riesgo incluido).'
