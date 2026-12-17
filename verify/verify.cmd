@echo off
rem ============================================================
rem DataSys UI delivery gate (layout overlap = 0, text
rem truncation = 0, size overflow = 0 and control overflow
rem = 0 required).
rem Renders every form offscreen (normal + minimum size) to
rem verify\screenshots\ and asserts layout_overlap_count == 0,
rem text_truncation_count == 0, size_overflow_count == 0 and
rem control_overflow_count == 0 (default and minimum size must
rem fit a 1080p@150 percent logical work area of 1280x688;
rem a data-filled steady state of the main form is scanned too).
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

echo [verify] running layout overlap + text truncation + size fit + control overflow gate ...
"%DOTNET_EXE%" run --project src\DataSys.App --no-build -- --verify-layout "%~dp0screenshots"
if errorlevel 1 (
    echo [verify] FAILED: layout_overlap_count / text_truncation_count / size_overflow_count / control_overflow_count is not 0, see JSON above and verify\screenshots
    exit /b 1
)

echo [verify] PASS: layout_overlap_count=0, text_truncation_count=0, size_overflow_count=0, control_overflow_count=0, screenshots saved to verify\screenshots
exit /b 0
