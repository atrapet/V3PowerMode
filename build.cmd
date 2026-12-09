@echo off
cd /d "%~dp0"
set "MSDLL=C:\Program Files\Minisforum Space\resources\assets\dll"
if not exist "%MSDLL%\WinRing0x64.sys" (
  echo Minisforum Space not found: %MSDLL%\WinRing0x64.sys is required.
  exit /b 1
)
if not exist bin mkdir bin
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ ^
  /win32manifest:app.manifest /out:bin\V3PowerMode.exe ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll V3PowerMode.cs || exit /b 1
copy /y "%MSDLL%\WinRing0x64.dll" bin\ >nul
copy /y "%MSDLL%\WinRing0x64.sys" bin\ >nul
echo Build OK: %~dp0bin\V3PowerMode.exe
