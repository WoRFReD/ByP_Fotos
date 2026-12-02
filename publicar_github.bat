@echo off
setlocal EnableDelayedExpansion

echo ====================================================
echo   COMPILANDO Y PUBLICANDO B^&P (ByP_Fotos.exe)
echo   by WoRFReD - Canal: FlashChip
echo ====================================================

pushd "%~dp0.."
set "SHARED_TOOLS=%CD%\SDK_Gradle"
popd

if exist "%SHARED_TOOLS%\.gh_bin\bin\gh.exe" set "PATH=%SHARED_TOOLS%\.gh_bin\bin;!PATH!"
if exist "%SHARED_TOOLS%\.git_bin\cmd\git.exe" set "PATH=%SHARED_TOOLS%\.git_bin\cmd;!PATH!"

:: Leer version desde App.xaml.cs
for /f "tokens=2 delims==" %%A in ('findstr /C:"AppVersion =" "%~dp0App.xaml.cs"') do set "RAW_VER=%%A"
set "VER=%RAW_VER:"=%"
set "VER=%VER:;=%"
set "VER=%VER: =%"
set "TAG=v%VER%"

echo [INFO] Version detectada: %TAG%
echo.

echo [1/3] Compilando ByP_Fotos.exe (%TAG%)...
taskkill /F /IM ByP_Fotos.exe >nul 2>&1
dotnet publish "%~dp0AsistenteFotosAndroid.csproj" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "%~dp0dist"
if %errorlevel% neq 0 (
    echo [ERROR] Fallo la compilacion.
    pause
    exit /b 1
)

echo.
echo [2/3] Sincronizando codigo con GitHub...
git add .
git diff --staged --quiet >nul 2>&1
if %errorlevel% neq 0 (
    git commit -m "Actualizacion version %TAG% - B&P by WoRFReD (FlashChip)"
)
git push -u origin main

echo.
echo [3/3] Publicando Release OTA en GitHub (%TAG%)...
gh release view %TAG% >nul 2>&1
if %errorlevel% equ 0 (
    gh release upload %TAG% "%~dp0dist\ByP_Fotos.exe" --clobber
) else (
    gh release create %TAG% "%~dp0dist\ByP_Fotos.exe" --title "B&P %TAG% — Backup SmartPhone & Ordena tus Fotos en PC" --notes "Release oficial de B&P %TAG% por WoRFReD - Canal: FlashChip. Ejecutable ByP_Fotos.exe listo para descargar o actualizar por OTA."
)

echo.
echo ====================================================
echo   [OK] PUBLICACION OTA COMPLETADA: %TAG%
echo ====================================================
pause
