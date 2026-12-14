@echo off
setlocal
set "RESULT=1"
title BatteryDock update
set "REPO=%~dp0."
set "APP=%LOCALAPPDATA%\Programs\BatteryDock"
set "STAMP=%APP%\installed-commit.txt"

rem Find Git in this process only. Windows PATH settings are not changed.
where git.exe >nul 2>nul
if not errorlevel 1 goto :git_ready
if exist "%ProgramFiles%\Git\cmd\git.exe" (
  set "PATH=%ProgramFiles%\Git\cmd;%PATH%"
  goto :git_ready
)
if exist "%LOCALAPPDATA%\Programs\Git\cmd\git.exe" (
  set "PATH=%LOCALAPPDATA%\Programs\Git\cmd;%PATH%"
  goto :git_ready
)
if exist "%ProgramFiles(x86)%\Git\cmd\git.exe" (
  set "PATH=%ProgramFiles(x86)%\Git\cmd;%PATH%"
  goto :git_ready
)
set "PATH=%SystemRoot%\System32\WindowsPowerShell\v1.0;%PATH%"
for /f "delims=" %%G in ('powershell.exe -NoProfile -NonInteractive -Command "Get-AppxPackage -Name 'OpenAI.CodexPrimaryRuntime*' -ErrorAction SilentlyContinue | Sort-Object Version -Descending | ForEach-Object { Join-Path $_.InstallLocation 'dependencies\native\git\cmd\git.exe' } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1"') do (
  if exist "%%G" (
    set "PATH=%%~dpG;%PATH%"
    goto :git_ready
  )
)
echo Git was not found on this PC.
echo Install Git for Windows, then run this updater again.
if /i "%~1"=="--check-git" exit /b 1
goto :end

:git_ready
git --version >nul 2>nul
if errorlevel 1 goto :fail
if /i "%~1"=="--check-git" (
  git --version
  echo Git detection OK. No update was run.
  exit /b 0
)
echo Downloading the latest version...
git -C "%REPO%" fetch -q origin main || goto :fail
for /f %%h in ('git -C "%REPO%" rev-parse origin/main') do set "NEW=%%h"
set "OLD="
if exist "%STAMP%" set /p OLD=<"%STAMP%"
if "%OLD%"=="%NEW%" (
  set "RESULT=0"
  echo You already have the latest version.
  start "" "%APP%\BatteryDock.exe"
  goto :end
)
echo.
echo Latest changes:
git -C "%REPO%" log -6 origin/main --format="  %%an: %%s"
echo.

set "RANGE=-20 origin/main"
if not "%OLD%"=="" set "RANGE=%OLD%..%NEW%"
git -C "%REPO%" log %RANGE% --format=%%an | findstr /v /x /c:"0skar11" >nul
if errorlevel 1 goto :build
if /i "%~1"=="--unattended" goto :build
echo Some of these changes were written by other people.
choice /c YN /m "Build and run them on this PC"
if errorlevel 2 (
  echo Cancelled. Nothing was changed.
  goto :end
)
:build
echo Preparing a clean source snapshot...
set "STAGE=%TEMP%\BatteryDock-update-%RANDOM%-%RANDOM%"
if exist "%STAGE%" goto :fail
mkdir "%STAGE%" || goto :fail
git -C "%REPO%" archive --format=zip --output="%STAGE%\source.zip" "%NEW%" || goto :fail
powershell.exe -NoProfile -NonInteractive -Command "$ErrorActionPreference='Stop'; $source=Join-Path $env:STAGE 'source'; [IO.Directory]::CreateDirectory($source) | Out-Null; Add-Type -AssemblyName System.IO.Compression.FileSystem; $archive=[IO.Compression.ZipFile]::OpenRead((Join-Path $env:STAGE 'source.zip')); try { foreach($entry in $archive.Entries) { if (($entry.FullName -ceq 'customtaskbar.cs' -and $archive.GetEntry('CustomTaskbar.cs')) -or ($entry.FullName -ceq 'batterydock.cs' -and $archive.GetEntry('BatteryDock.cs')) -or ($entry.FullName -ceq 'soundmodule.cs' -and $archive.GetEntry('SoundModule.cs'))) { continue }; $target=[IO.Path]::GetFullPath((Join-Path $source $entry.FullName)); if (!$target.StartsWith($source + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid archive path' }; if ($entry.FullName.EndsWith('/')) { [IO.Directory]::CreateDirectory($target) | Out-Null } else { [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null; $inputFile=$entry.Open(); $outputFile=[IO.File]::Create($target); try { $inputFile.CopyTo($outputFile) } finally { $outputFile.Dispose(); $inputFile.Dispose() } } } } finally { $archive.Dispose() }; Get-ChildItem -LiteralPath $source -Filter '*.cs' -File | ForEach-Object { $text=[IO.File]::ReadAllText($_.FullName); [IO.File]::WriteAllText($_.FullName,$text,(New-Object Text.UTF8Encoding($true))) }"
if errorlevel 1 goto :fail
set "SOURCE=%STAGE%\source"
echo Building...
pushd "%SOURCE%" || goto :fail
call .\build.bat >"%STAGE%\build.log" 2>&1
set "BUILD_RESULT=%ERRORLEVEL%"
popd
type "%STAGE%\build.log"
if not "%BUILD_RESULT%"=="0" goto :fail
if not exist "%SOURCE%\BatteryDock.exe" goto :fail
rem A battery-only fallback must not replace the full installed program.
findstr /i /c:"WARNING" /c:"error CS" /c:"warning CS" "%STAGE%\build.log" >nul
if not errorlevel 1 goto :fail

echo Installing...
set "BACKUP=%APP%\backups\update-%RANDOM%-%RANDOM%"
if exist "%BACKUP%" goto :fail
mkdir "%BACKUP%" || goto :fail
copy /y "%APP%\BatteryDock.exe" "%BACKUP%\" >nul || goto :fail
copy /y "%APP%\*.cs" "%BACKUP%\" >nul
copy /y "%APP%\*.ini" "%BACKUP%\" >nul
copy /y "%APP%\build.bat" "%BACKUP%\" >nul
if exist "%STAMP%" copy /y "%STAMP%" "%BACKUP%\" >nul
"%APP%\BatteryDock.exe" --exit
powershell.exe -NoProfile -NonInteractive -Command "$target=Join-Path $env:APP 'BatteryDock.exe'; foreach($p in @(Get-Process -Name BatteryDock -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $target })) { if (!$p.WaitForExit(10000)) { exit 1 } }; exit 0"
if errorlevel 1 goto :fail
copy /y "%SOURCE%\BatteryDock.exe" "%APP%\" >nul || goto :restart_old
copy /y "%SOURCE%\*.cs" "%APP%\" >nul || goto :restart_old
copy /y "%SOURCE%\build.bat" "%APP%\" >nul || goto :restart_old
copy /y "%SOURCE%\README.txt" "%APP%\" >nul || goto :restart_old
powershell.exe -NoProfile -NonInteractive -Command "$ErrorActionPreference='Stop'; function FileHash($file) { $stream=[IO.File]::OpenRead($file); $sha=[Security.Cryptography.SHA256]::Create(); try { return [BitConverter]::ToString($sha.ComputeHash($stream)) } finally { $sha.Dispose(); $stream.Dispose() } }; $built=Join-Path $env:SOURCE 'BatteryDock.exe'; $installed=Join-Path $env:APP 'BatteryDock.exe'; if ((FileHash $built) -ne (FileHash $installed)) { exit 1 }; $p=Start-Process -FilePath $installed -WindowStyle Hidden -PassThru; if ($p.WaitForExit(3000)) { exit 1 }; exit 0"
if errorlevel 1 goto :restart_old
>"%STAMP%" echo %NEW%
set "RESULT=0"
echo.
echo Done. BatteryDock is updated and running.
echo Backup: %BACKUP%
goto :end

:restart_old
copy /y "%BACKUP%\BatteryDock.exe" "%APP%\" >nul
copy /y "%BACKUP%\*.cs" "%APP%\" >nul
copy /y "%BACKUP%\build.bat" "%APP%\" >nul
if exist "%BACKUP%\installed-commit.txt" copy /y "%BACKUP%\installed-commit.txt" "%APP%\" >nul
:fail
echo.
echo UPDATE FAILED. The existing installation was kept or restored.
start "" "%APP%\BatteryDock.exe"

:end
echo.
if /i "%~1"=="--unattended" exit /b %RESULT%
pause
exit /b %RESULT%
