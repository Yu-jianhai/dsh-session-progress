@echo off
rem DSH progress widget - Win32 native build (no WPF, no WinForms, no SDK).
rem Compiler: the .NET Framework 4.0 C# 5 compiler that ships with Windows.
setlocal
cd /d "%~dp0"

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo [build] csc.exe not found
  exit /b 1
)

set "SRC=src\Win32.cs src\Json.cs src\Data.cs src\Shapes.cs src\Compose.cs src\Render.cs src\Layered.cs src\Widget.cs src\Tray.cs src\Program.cs"

"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /warn:4 ^
  /out:DSHProgressWidget.exe ^
  /win32manifest:app.manifest ^
  /r:System.dll /r:System.Drawing.dll ^
  %SRC%

if errorlevel 1 (
  echo [build] failed
  exit /b 1
)

for %%F in (DSHProgressWidget.exe) do echo [build] ok %%F %%~zF bytes
endlocal
