@echo off
rem ============================================================
rem DataSys release packaging (single step, always use this):
rem   1) publish self-contained single-file exe -> publish\
rem   2) create versioned zip -> publish\DataSys.App-<version>.zip
rem Version is read from csproj automatically (never hardcoded).
rem ASCII only: cmd.exe parses batch files in ANSI codepage.
rem ============================================================
setlocal
cd /d "%~dp0.."

set "DOTNET_EXE=%~d0\dotnet\dotnet.exe"
if not exist "%DOTNET_EXE%" set "DOTNET_EXE=dotnet"

set "VER="
for /f "tokens=3 delims=<>" %%v in ('findstr /c:"<Version>" src\DataSys.App\DataSys.App.csproj') do set "VER=%%v"
if "%VER%"=="" (
    echo [pack] FAILED: cannot read Version from DataSys.App.csproj
    exit /b 1
)

rem Only stop an instance launched from THIS repo's publish folder: that exe is locked while it runs.
rem DataSys copies in other folders (other data) are never touched.
echo [pack] stopping instance running from publish folder (exe would be locked otherwise) ...
powershell -NoProfile -Command "$t=[IO.Path]::GetFullPath('publish\DataSys.App.exe'); Get-CimInstance Win32_Process -Filter \"Name='DataSys.App.exe'\" | Where-Object { $_.ExecutablePath -and ([IO.Path]::GetFullPath($_.ExecutablePath) -ieq $t) } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }"

echo [pack] publishing v%VER% ...
"%DOTNET_EXE%" publish src\DataSys.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
if errorlevel 1 (
    echo [pack] PUBLISH FAILED
    exit /b 1
)

echo [pack] verifying exe version ...
powershell -NoProfile -Command "$v=(Get-Item 'publish\DataSys.App.exe').VersionInfo.FileVersion; if($v -ne '%VER%.0'){ Write-Host ('[pack] FAILED: exe version ' + $v + ' != ' + '%VER%'); exit 1 }"
if errorlevel 1 exit /b 1

echo [pack] creating versioned zip ...
powershell -NoProfile -Command "Compress-Archive -Path 'publish\DataSys.App.exe' -DestinationPath ('publish\DataSys.App-' + '%VER%' + '.zip') -Force"
if errorlevel 1 (
    echo [pack] ZIP FAILED
    exit /b 1
)

echo [pack] DONE: publish\DataSys.App.exe (v%VER%) + publish\DataSys.App-%VER%.zip

rem Isolated smoke test (empty dir + exe from the zip; v1.9: automated, lives in tools\smoke).
rem Pass -SkipSmoke to skip (full delivery requires it green).
if /i "%~1"=="-SkipSmoke" (
    echo [pack] smoke skipped by -SkipSmoke ^(manual run: tools\smoke\smoke.ps1 -Version %VER%^)
    exit /b 0
)
echo [pack] running isolated smoke test (takes a few minutes) ...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0smoke\smoke.ps1" -Version "%VER%"
if errorlevel 1 (
    echo [pack] SMOKE FAILED
    exit /b 1
)
echo [pack] ALL GREEN: exe + zip + smoke test passed.
exit /b 0
