@echo off
set "APPDIR=%~dp0app\bin\Release\net10.0-windows"
if not exist "%APPDIR%\IrodoriReader.exe" (
  echo [setup] dotnet build -c Release ...
  cd /d "%~dp0app"
  dotnet build -c Release
  if errorlevel 1 (echo build failed & pause & exit /b 1)
)
start "" "%APPDIR%\IrodoriReader.exe"
