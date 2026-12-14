@echo off
rem Builds BatteryDock.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
rem   build.bat              BatteryDock.cs, plus the sound module when SoundModule.cs is present
rem   build.bat standalone   BatteryDock.cs only
rem The sound module (SoundModule.cs + EqModule.cs + MicBoost.cs, written separately; Island.cs, the top-centre panel, rides along; SoundTest.cs is
rem its test harness and is not included) uses the WinRT media and device APIs (media sessions, Bluetooth
rem audio receiver), so it is compiled with the Windows metadata it documents. A module docks right of the battery capsule by implementing
rem ITaskbarRowModule (see BatteryDock.cs). If the combined build fails, the standalone exe is
rem built instead and a WARNING is printed.
setlocal
cd /d "%~dp0"
set "FW=C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
set "CSC=%FW%\csc.exe"
set "WINMD=%WINDIR%\System32\WinMetadata"
if not exist "%CSC%" (
  echo csc.exe not found at %CSC%
  exit /b 1
)
set "COMMON=/nologo /target:winexe /optimize+ /debug- /warn:4 /platform:anycpu /utf8output /out:BatteryDock.exe /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll"

if /i "%~1"=="standalone" goto standalone
if not exist "SoundModule.cs" goto standalone

set "SCRCPY_ARCHIVE=%BATTERYDOCK_SCRCPY_ARCHIVE%"
if not defined SCRCPY_ARCHIVE set "SCRCPY_ARCHIVE=%TEMP%\BatteryDock-scrcpy-win64-v5.1.zip"
set "SCRCPY_SHA256=c605b06a5875f54dcceecc499dcee0eca0e3102ecfacf738660c12dbcbdc78d4"
if not exist "%SCRCPY_ARCHIVE%" (
  echo Downloading verified scrcpy v5.1 runtime...
  powershell -NoProfile -ExecutionPolicy Bypass -Command "$ProgressPreference='SilentlyContinue'; Invoke-WebRequest -Uri 'https://github.com/Genymobile/scrcpy/releases/download/v5.1/scrcpy-win64-v5.1.zip' -OutFile '%SCRCPY_ARCHIVE%'"
  if errorlevel 1 (
    if not defined BATTERYDOCK_SCRCPY_ARCHIVE del /q "%SCRCPY_ARCHIVE%" >nul 2>nul
    echo ERROR: Could not download the scrcpy runtime.
    exit /b 1
  )
)
powershell -NoProfile -Command "$sha = New-Object Security.Cryptography.SHA256Managed; $hash = [BitConverter]::ToString($sha.ComputeHash([IO.File]::ReadAllBytes('%SCRCPY_ARCHIVE%'))).Replace('-', '').ToLowerInvariant(); if ($hash -ne '%SCRCPY_SHA256%') { exit 1 }"
if errorlevel 1 (
  if not defined BATTERYDOCK_SCRCPY_ARCHIVE del /q "%SCRCPY_ARCHIVE%" >nul 2>nul
  echo ERROR: The scrcpy archive failed its SHA-256 verification.
  exit /b 1
)

set "SOUND=SoundModule.cs"
if exist "EqModule.cs" set "SOUND=%SOUND% EqModule.cs"
if exist "MicBoost.cs" set "SOUND=%SOUND% MicBoost.cs"
if exist "SoundRowModule.cs" set "SOUND=%SOUND% SoundRowModule.cs"
if exist "Island.cs" set "SOUND=%SOUND% Island.cs"
if exist "CustomTaskbar.cs" set "SOUND=%SOUND% CustomTaskbar.cs"
"%CSC%" %COMMON% /r:"%FW%\WPF\UIAutomationClient.dll" /r:"%FW%\WPF\UIAutomationTypes.dll" /r:"%FW%\WPF\WindowsBase.dll" /r:"%FW%\System.Runtime.dll" /r:"%FW%\System.Runtime.InteropServices.WindowsRuntime.dll" /r:"%WINMD%\Windows.Foundation.winmd" /r:"%WINMD%\Windows.Media.winmd" /r:"%WINMD%\Windows.Storage.winmd" /r:"%WINMD%\Windows.Devices.winmd" BatteryDock.cs %SOUND%
if errorlevel 1 goto fallback
echo Build OK: %~dp0BatteryDock.exe  [BatteryDock.cs %SOUND%]
exit /b 0

:fallback
echo WARNING: the sound module did not compile (errors above). Building BatteryDock.cs alone.

:standalone
"%CSC%" %COMMON% BatteryDock.cs
if errorlevel 1 (
  echo Build FAILED
  exit /b 1
)
echo Build OK: %~dp0BatteryDock.exe  [BatteryDock.cs]
exit /b 0
