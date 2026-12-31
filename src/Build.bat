@echo off
chcp 65001 >nul
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo Компилятор csc.exe не найден. Нужен .NET Framework 4.x.
    if not defined CI pause
    exit /b 1
)
set "ICO="
if exist "app.ico" set "ICO=/win32icon:app.ico"
"%CSC%" /nologo /target:winexe /codepage:65001 /out:"PC Boost.exe" /win32manifest:app.manifest %ICO% ^
 /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
 /r:System.ServiceProcess.dll /r:System.Management.dll /r:System.Web.Extensions.dll ^
 /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll ^
 Program.cs
if errorlevel 1 (
    echo.
    echo Сборка не удалась. Пришлите текст ошибки выше.
    if not defined CI pause
    exit /b 1
)
echo.
echo Готово: "PC Boost.exe" лежит в этой папке.
if not defined CI pause
