@echo off
rem Starts VimmBridge from source. Needs the .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0
cd /d "%~dp0VimmBridge"
dotnet run -c Release
pause
