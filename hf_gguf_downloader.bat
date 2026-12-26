@echo off
setlocal
title HF GGUF Downloader
chcp 65001 >nul

REM ------------------------------------------------------------------
REM  HF GGUF Downloader - Startskript
REM  Prueft Python/PIP, installiert huggingface_hub falls noetig,
REM  startet dann das interaktive CLI-Tool.
REM ------------------------------------------------------------------

set "SCRIPT_DIR=%~dp0"
set "PY_SCRIPT=%SCRIPT_DIR%hf_gguf_downloader.py"

REM ---- Python finden (python, dann py-Launcher) ----
set "PY_CMD="
where python >nul 2>&1
if %errorlevel%==0 set "PY_CMD=python"

if not defined PY_CMD (
    where py >nul 2>&1
    if %errorlevel%==0 set "PY_CMD=py -3"
)

if not defined PY_CMD (
    echo.
    echo [FEHLER] Python wurde nicht gefunden.
    echo Bitte Python installieren: https://www.python.org/downloads/
    echo ^(Wichtig beim Installieren: "Add Python to PATH" ankreuzen^)
    echo.
    pause
    exit /b 1
)

echo [OK] Python gefunden:
%PY_CMD% --version

REM ---- huggingface_hub pruefen / installieren ----
%PY_CMD% -c "import huggingface_hub" >nul 2>&1
if %errorlevel%==0 (
    echo [OK] huggingface_hub ist installiert.
) else (
    echo.
    echo [INFO] Installiere huggingface_hub via pip ...
    %PY_CMD% -m pip install -U huggingface_hub
    if not %errorlevel%==0 (
        echo.
        echo [FEHLER] pip-Installation fehlgeschlagen.
        echo Manuell versuchen:  %PY_CMD% -m pip install -U huggingface_hub
        echo.
        pause
        exit /b 1
    )
    echo [OK] huggingface_hub installiert.
)

REM ---- Tool starten ----
echo.
%PY_CMD% "%PY_SCRIPT%"

echo.
pause
