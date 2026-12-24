# ohfilter-min — aislamiento de carga

Variante mínima de diagnóstico (ver docs/FASE3-DRIVER-V0.md,
corrección 5). No es un filtro: `DriverEntry` registra
`LastInitStage=99` en `HKLM\SYSTEM\CurrentControlSet\Services\OhFilterMin`
y devuelve `STATUS_SUCCESS`; unload registra 100.

Prueba manual segura (PowerShell administrador, test-signing ya
activo, sin INF ni bindings, no toca la red):

```powershell
cd "D:\Programacion\Mis Proyectos\Open Hotspot"
Copy-Item .\driver\ohfilter-min\ohfilter-min.sys C:\Windows\System32\drivers\ohfilter-min.sys -Force
sc.exe create OhFilterMin type= kernel start= demand binPath= C:\Windows\System32\drivers\ohfilter-min.sys
sc.exe start OhFilterMin
sc.exe query OhFilterMin
Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\OhFilterMin" | Format-List LastInitStage,LastInitStatus
sc.exe stop OhFilterMin
sc.exe delete OhFilterMin
Remove-Item C:\Windows\System32\drivers\ohfilter-min.sys -Force
```

Éxito: RUNNING y etapa 99 (100 tras stop). Si `sc start` da 487 y
no hay etapa, el loader rechaza la imagen del toolchain antes de
`DriverEntry`.
