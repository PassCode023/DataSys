@echo off
rem ============================================================
rem DataSys UI delivery gate (layout overlap = 0 and text
rem truncation = 0 required). Renders every form offscreen
rem (normal + minimum size) to verify\screenshots\ and asserts
rem layout_overlap_count == 0 and text_truncation_count == 0.
rem The gate never touches real user data (the exe pins its
rem data root to a throwaway folder for --verify-layout).
rem ASCII only: cmd.exe parses batch files in ANSI codepage.
rem CRLF line endings: enforced by .gitattributes for *.cmd.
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

echo [verify] running layout overlap + text truncation gate ...
"%DOTNET_EXE%" run --project src\DataSys.App --no-build -- --verify-layout "%~dp0screenshots"
if errorlevel 1 (
    echo [verify] FAILED: layout_overlap_count or text_truncation_count is not 0, see JSON above and verify\screenshots
    exit /b 1
)

echo [verify] PASS: layout_overlap_count=0, text_truncation_count=0, screenshots saved to verify\screenshots
exit /b 0
