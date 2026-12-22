@echo off
rem Builds Rust Build. Everything that is missing (Godot, export templates, .NET SDK, ...) is downloaded into .tools\
rem   build.bat                     Windows x64   ->  build\windows\RustBuildEditor.exe
rem   build.bat <target> [...]      windows, windows-arm64, linux, linux-arm64, android, all
rem   build.bat setup               only download the build tools
rem   build.bat editor              open the project in the Godot editor
rem   build.bat clean               delete build output and caches (.tools\ is kept)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\build.ps1" %*
set RC=%errorlevel%
rem started by a double-click: keep the window open
echo %cmdcmdline% | findstr /i /c:"%~nx0" >nul && if "%~1"=="" pause
exit /b %RC%
