@echo off
rem ============================================================
rem DataSys UI delivery gate (layout overlap = 0 required)
rem Renders every form offscreen (normal + minimum size) to
rem verify\screenshots\ and asserts layout_overlap_count == 0.
rem ASCII only: cmd.exe parses batch files in ANSI codepage.
rem ============================================================
setlocal
cd /d "%~dp0.."

set "DOTNET_EXE=%~d0\dotnet\dotnet.exe"
if not exist "%DOTNET_EXE%" set "DOTNET_EXE=dotnet"

echo [verify] building DataSys.App ...
"%DOTNET_EXE%" build src\DataSys.App -v q -nologo
if errorlevel 1 (
    echo [verify] BUILD FAILED
    exit /b 1
)

echo [verify] running layout overlap gate ...
"%DOTNET_EXE%" run --project src\DataSys.App --no-build -- --verify-layout "%~dp0screenshots"
if errorlevel 1 (
    echo [verify] FAILED: layout_overlap_count is not 0, see JSON above and verify\screenshots
    exit /b 1
)

echo [verify] PASS: layout_overlap_count=0, screenshots saved to verify\screenshots
exit /b 0
