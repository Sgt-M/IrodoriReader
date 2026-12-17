@echo off
rem Usage: start-server.bat [quality|fast|cpu]  (default: quality)
rem NOTE: Normally the app (IrodoriReader) starts/stops the server automatically.
rem       Use this only for manual operation (ManageTtsServer=false).
set "MODE=%~1"
if "%MODE%"=="" set "MODE=quality"
cd /d "%~dp0server"
if not exist ".venv\Scripts\python.exe" (
  echo [setup] uv sync --extra cu128 ...
  uv sync --extra cu128
  if errorlevel 1 (echo setup failed & pause & exit /b 1)
)
if /i "%MODE%"=="fast" (
  set "IRODORI_PORT=8089"
  set "IRODORI_HF_CHECKPOINT=Aratako/Irodori-TTS-v5-Small-MF"
  set "IRODORI_MODEL_PRECISION=bf16"
  set "LOG=server-fast.log"
) else if /i "%MODE%"=="cpu" (
  set "IRODORI_PORT=8090"
  set "IRODORI_HF_CHECKPOINT=Aratako/Irodori-TTS-v5-Small-MF"
  set "IRODORI_MODEL_PRECISION=fp32"
  set "IRODORI_MODEL_DEVICE=cpu"
  set "IRODORI_CODEC_DEVICE=cpu"
  set "LOG=server-cpu.log"
) else (
  set "IRODORI_PORT=8088"
  set "IRODORI_HF_CHECKPOINT=Aratako/Irodori-TTS-v5-Small"
  set "IRODORI_MODEL_PRECISION=fp32"
  set "LOG=server.log"
)
start "IrodoriTTS-%MODE%" /MIN cmd /c ".venv\Scripts\python.exe -m irodori_openai_tts > %LOG% 2>&1"
echo Started %MODE% server (port %IRODORI_PORT%). Log: server\%LOG%
echo Health: http://127.0.0.1:%IRODORI_PORT%/health