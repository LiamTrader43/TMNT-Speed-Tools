@echo off
rem Builds TMNT-Speed-Tools.exe (needs the .NET SDK). GameDir: where the game is installed.
set GAMEDIR=%~1
if "%GAMEDIR%"=="" set GAMEDIR=D:\SteamLibrary\steamapps\common\TMNT
dotnet build "%~dp0src\TMNT-Speed-Tools.csproj" -c Release -p:GameDir="%GAMEDIR%" || exit /b 1
copy /y "%~dp0src\bin\Release\net48\TMNT-Speed-Tools.exe" "%~dp0" >nul
