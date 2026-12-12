@echo off
rem Configure, build and test the core. Usage: build.cmd [preset]
rem Default: MSVC via vcvars64 (windows-release). If the MSVC environment
rem cannot be set up, falls back to the Zig clang toolchain (windows-zig-release).
setlocal
cd /d "%~dp0"
set "PRESET=%~1"
if /i "%PRESET%"=="windows-zig-release" goto build
call "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat" >nul 2>nul
where cl >nul 2>nul
if errorlevel 1 goto nomsvc
if "%PRESET%"=="" set "PRESET=windows-release"
goto build
:nomsvc
if not "%PRESET%"=="" (
  echo MSVC environment unavailable; cannot build preset %PRESET%
  exit /b 1
)
echo MSVC environment unavailable, using the Zig fallback toolchain
set "PRESET=windows-zig-release"
:build
cmake --preset %PRESET% || exit /b 1
cmake --build --preset %PRESET% || exit /b 1
ctest --preset %PRESET% || exit /b 1
