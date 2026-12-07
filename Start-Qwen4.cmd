@echo off
setlocal
cd /d "%~dp0"
set "BASALT_TAG="
if exist "%~dp0engine\active-version.txt" (
  for /f "delims=" %%V in ('findstr /r /x "v[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*" "%~dp0engine\active-version.txt"') do set "BASALT_TAG=%%V"
  if not defined BASALT_TAG (echo Invalid active engine version. & exit /b 1)
) else (
  set "BASALT_TAG=v0.7.0"
)
set "ENGINE=%~dp0engine\basalt-%BASALT_TAG%-windows-x64"
set "VIRTUAL_ENV=%ENGINE%\.venv"
set "PATH=%VIRTUAL_ENV%\Scripts;%PATH%"
set "PYTHONUTF8=1"
set "USERPROFILE=%~dp0runtime"
set "HOME=%USERPROFILE%"
if not exist "%USERPROFILE%" mkdir "%USERPROFILE%"
echo Qwen4 Basalt: http://127.0.0.1:8094/
echo API: http://127.0.0.1:8094/v1   Model: qwen4-35b-a3b
echo Press Ctrl+C in this window to stop the server.
"%ENGINE%\bin\basalt.exe" serve --config "%~dp0basalt_config.json"
if errorlevel 1 pause
