@echo off
taskkill /F /IM IrodoriReader.exe 2>nul
for /f "tokens=5" %%p in ('netstat -ano ^| findstr ":8088" ^| findstr "LISTENING"') do taskkill /F /PID %%p 2>nul
for /f "tokens=5" %%p in ('netstat -ano ^| findstr ":8089" ^| findstr "LISTENING"') do taskkill /F /PID %%p 2>nul
for /f "tokens=5" %%p in ('netstat -ano ^| findstr ":8090" ^| findstr "LISTENING"') do taskkill /F /PID %%p 2>nul
echo Stopped IrodoriReader and TTS servers.