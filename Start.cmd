@echo off
setlocal
cd /d "%~dp0"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "DOTNET_NOLOGO=true"
dotnet build MyWebApi.csproj -c Release --source . -p:NuGetAudit=false || (pause & exit /b 1)
start "" "%~dp0bin\Release\net8.0-windows\MyWebApi.exe"
