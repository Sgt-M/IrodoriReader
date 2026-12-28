@echo off
rem ================================================================
rem  IrodoriReader - TTS server setup (run ONCE before first use)
rem ================================================================
rem Requires: uv  (https://docs.astral.sh/uv/getting-started/installation/)
rem Downloads PyTorch and dependencies (~3-4 GB) - may take a while.
rem NVIDIA GPU: cu128 (default below). CPU-only machines: instead run
rem manually inside the server folder:  uv sync --extra cpu
cd /d "%~dp0server"
if exist ".venv\Scripts\python.exe" (
  echo Server environment already exists: server\.venv
  echo Nothing to do.
  pause
  exit /b 0
)
where uv >nul 2>nul
if errorlevel 1 (
  echo [ERROR] uv was not found on PATH.
  echo Install uv first, then run this script again:
  echo   https://docs.astral.sh/uv/getting-started/installation/
  pause
  exit /b 1
)
echo Running: uv sync --extra cu128   (for NVIDIA GPUs)
echo Please wait - this downloads several GB...
uv sync --extra cu128
if errorlevel 1 (
  echo.
  echo [ERROR] uv sync failed.
  echo CPU-only machines: run "uv sync --extra cpu" in the server folder.
  pause
  exit /b 1
)
echo.
echo Done: server\.venv is ready.
echo NOTE: The AI model (~5 GB) downloads automatically on first app launch.
pause