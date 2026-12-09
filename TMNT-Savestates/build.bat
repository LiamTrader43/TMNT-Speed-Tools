@echo off
rem Builds TMNT-Savestates.exe (needs the .NET SDK). GameDir: where the game is installed.
set GAMEDIR=%~1
if "%GAMEDIR%"=="" set GAMEDIR=D:\SteamLibrary\steamapps\common\TMNT
dotnet build "%~dp0src\TMNT-Savestates.csproj" -c Release -p:GameDir="%GAMEDIR%" || exit /b 1
copy /y "%~dp0src\bin\Release\net48\TMNT-Savestates.exe" "%~dp0" >nul
