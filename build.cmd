@echo off
rem Compila e abre o SearchPC (Debug rápido para desenvolvimento).
cd /d "%~dp0"
taskkill /im SearchPC.exe /f >nul 2>&1
echo Compilando SearchPC...
dotnet build SearchPC.sln -c Release > build.log 2>&1
echo EXITCODE=%ERRORLEVEL% >> build.log
type build.log
findstr /c:"EXITCODE=0" build.log >nul && start "" "src\SearchPC.App\bin\Release\net8.0-windows\SearchPC.exe"
