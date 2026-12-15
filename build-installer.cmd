@echo off
rem Gera os arquivos de release em .\dist:
rem   SearchPC-Setup-<versao>.exe   (instalador, precisa do Inno Setup 6)
rem   SearchPC-<versao>-win-x64-portable.zip
rem   SHA256SUMS.txt                (conferido pela atualizacao automatica)
rem Uso: build-installer.cmd [versao]     ex.: build-installer.cmd 1.0.0
setlocal
cd /d "%~dp0"
rem Chamado a partir do PowerShell 7, o PSModulePath herdado faz o Windows PowerShell
rem carregar os modulos errados (Get-FileHash some). Vazio = caminhos padrao do powershell.exe.
set "PSModulePath="
set VERSION=%~1
if "%VERSION%"=="" set VERSION=1.0.0

echo === SearchPC %VERSION% ===> installer.log
taskkill /im SearchPC.exe /f >nul 2>&1
if exist publish rmdir /s /q publish
if not exist dist mkdir dist

echo Publicando (self-contained, arquivo unico)...
dotnet publish src\SearchPC.App\SearchPC.App.csproj -c Release -r win-x64 -p:Version=%VERSION% -p:DebugType=none -o publish\win-x64 >> installer.log 2>&1
if errorlevel 1 goto fail

echo Criando ZIP portatil...
powershell -NoProfile -Command "Compress-Archive -Path 'publish\win-x64\*' -DestinationPath 'dist\SearchPC-%VERSION%-win-x64-portable.zip' -Force" >> installer.log 2>&1
if errorlevel 1 goto fail

set ISCC=
for %%P in ("%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" "%ProgramFiles%\Inno Setup 6\ISCC.exe" "%LocalAppData%\Programs\Inno Setup 6\ISCC.exe") do if exist %%P set ISCC=%%P
if not defined ISCC (
  echo Inno Setup 6 nao encontrado - instalador .exe nao gerado. >> installer.log
  echo Instale com: winget install JRSoftware.InnoSetup >> installer.log
  goto done
)
echo Gerando instalador...
%ISCC% /DAppVersion=%VERSION% installer\SearchPC.iss >> installer.log 2>&1
if errorlevel 1 goto fail

:done
rem SHA256 pelo .NET (nao depende de nenhum modulo do PowerShell)
powershell -NoProfile -Command "$ErrorActionPreference = 'Stop'; $sha = [Security.Cryptography.SHA256]::Create(); $f = Get-ChildItem 'dist' -File | Where-Object { $_.Name -like '*%VERSION%*' -and $_.Extension -in '.exe','.zip' }; if (-not $f) { throw 'nenhum arquivo da versao %VERSION% em dist' }; $f | ForEach-Object { $s = [IO.File]::OpenRead($_.FullName); try { $h = -join ($sha.ComputeHash($s) | ForEach-Object { $_.ToString('x2') }) } finally { $s.Dispose() }; '{0}  {1}' -f $h, $_.Name } | Set-Content -Encoding ascii 'dist\SHA256SUMS.txt'" >> installer.log 2>&1
if errorlevel 1 goto fail
echo EXITCODE=0 >> installer.log
type installer.log
dir /b dist
exit /b 0

:fail
echo EXITCODE=1 >> installer.log
type installer.log
exit /b 1
