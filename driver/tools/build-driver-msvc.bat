@echo off
rem Equivalente local del workflow build-driver: requiere Visual Studio
rem con "Desktop development with C++". El WDK/SDK se descarga de NuGet
rem oficial (version fijada en el .ps1); no hace falta instalar el WDK.
rem Salida sin firmar en artifacts\driver-msvc\.
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build-driver-msvc.ps1" %*
exit /b %ERRORLEVEL%
