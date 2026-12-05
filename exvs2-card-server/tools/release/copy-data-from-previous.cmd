@echo off
setlocal
rem Copies your cards, history, settings and game folders from an earlier test build into this one.
rem It picks the earlier exvs2-client-* build in this _re folder whose data\cardserver.db was used most recently
rem (newest of cardserver.db and cardserver.db-wal: the database writes to the -wal file, so the .db time alone can be hours old)
rem (builds without data, like a fresh unzip, are skipped). Or pass a folder: copy-data-from-previous.cmd "..\exvs2-client-test-..."
tasklist /fi "imagename eq exvs2-client.exe" | find /i "exvs2-client.exe" >nul && (echo Close the running Client from the tray first. & pause & exit /b 1)
set "HERE=%~dp0"
if "%HERE:~-1%"=="\" set "HERE=%HERE:~0,-1%"
set "OLD=%~1"
if not "%OLD%"=="" goto have
for /f "usebackq delims=" %%D in (`powershell -NoProfile -Command "$h='%HERE%'; Get-ChildItem -Directory -LiteralPath (Split-Path $h) -Filter 'exvs2-client-*' | Where-Object { $_.FullName -ne $h -and $_.Name -notlike '*newplayer*' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'data\cardserver.db')) } | Sort-Object { Get-ChildItem -LiteralPath (Join-Path $_.FullName 'data') -Filter 'cardserver.db*' | Where-Object { $_.Name -in 'cardserver.db','cardserver.db-wal' } | ForEach-Object { $_.LastWriteTime } | Sort-Object -Descending | Select-Object -First 1 } -Descending | Select-Object -First 1 -ExpandProperty FullName"`) do set "OLD=%%D"
:have
if "%OLD%"=="" (echo No earlier build with data was found next to this folder. & pause & exit /b 1)
if not exist "%OLD%\data\cardserver.db" (echo %OLD% has no data\cardserver.db. & pause & exit /b 1)
echo Copy data from:
echo   %OLD%
echo into:
echo   %HERE%
if exist "%HERE%\data\cardserver.db" echo This build already has data: it will be overwritten by the copy.
choice /c YN /m "Go ahead"
if errorlevel 2 exit /b 1
robocopy "%OLD%\data" "%HERE%\data" /E /XF client.lock /NFL /NDL /NJH /NJS
rem [2026-11-24] The build ships a starter cardserver.json, so "copy only when missing" never carried over your real one
rem (ports, game folders, matchmaking, every setting). Copy the earlier one over it; the starter is kept as a backup.
if not exist "%OLD%\cardserver.json" goto nojson
if not exist "%HERE%\cardserver.json" goto copyjson
set "BAK=%HERE%\cardserver.starter.json"
if exist "%BAK%" for /f "usebackq delims=" %%T in (`powershell -NoProfile -Command "Get-Date -Format yyyyMMdd-HHmmss"`) do set "BAK=%HERE%\cardserver.starter-%%T.json"
copy /y "%HERE%\cardserver.json" "%BAK%" >nul || (echo Could not back up this build's cardserver.json; it was left as it is. & goto nojson)
echo This build's starter cardserver.json was saved as %BAK%
:copyjson
copy /y "%OLD%\cardserver.json" "%HERE%\cardserver.json" >nul && echo Copied cardserver.json from the earlier build.
:nojson
rem When the earlier build had no cardserver.json and this one still has the starter (empty matchUrl), the script
rem below has nothing to carry over; with the copy above it finds the address already set and leaves the file alone.
if exist "%HERE%\copy-matchmaking-from-previous.ps1" (
  echo Checking matchmaking in cardserver.json...
  powershell -NoProfile -ExecutionPolicy Bypass -File "%HERE%\copy-matchmaking-from-previous.ps1" -Here "%HERE%" -Old "%OLD%"
) else (
  echo copy-matchmaking-from-previous.ps1 is missing; matchmaking was not merged.
)
echo Done. Start exvs2-client.exe in this folder.
pause
