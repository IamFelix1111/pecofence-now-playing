:: SPDX-License-Identifier: LGPL-3.0-or-later
@echo off
rem Builds the program into the folder above this one. The .NET 10 SDK does it (dotnet publish).
rem The SDK leaves out of the build whatever lies in the folder it publishes to, so it publishes
rem to source\out first; then the files go up one folder.
cd /d "%~dp0.."
dotnet publish source\PfNowPlaying.csproj -c Release -r win-x64 --self-contained false -o source\out
if errorlevel 1 goto failed
copy /y "source\out\PfNowPlaying.*" . >nul
if errorlevel 1 goto failed
copy /y source\out\WinRT.Runtime.dll . >nul
if errorlevel 1 goto failed
copy /y source\out\Microsoft.Windows.SDK.NET.dll . >nul
if errorlevel 1 goto failed
echo Done: PfNowPlaying.exe is in the folder above source.
pause
exit /b 0
:failed
echo.
echo The build failed. A running fence keeps its files: refresh the fence or close PecoFence, then try again.
pause
exit /b 1
