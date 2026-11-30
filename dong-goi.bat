@echo off
title Dong goi Themis OJ (Single EXE + ZIP)
cd /d "%~dp0"
echo Dang dong goi ThemisOJ thanh 1 file EXE doc lap (khong can cai .NET)...
dotnet publish ThemisOJ.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "%~dp0Release-Package"
if %errorlevel% neq 0 (
    echo Dong goi that bai!
    pause
    exit /b 1
)
echo Dang nen thanh ThemisOJ-Setup.zip...
powershell -NoProfile -Command "if (Test-Path 'ThemisOJ-Setup.zip') { Remove-Item 'ThemisOJ-Setup.zip' -Force }; Compress-Archive -Path 'Release-Package\*' -DestinationPath 'ThemisOJ-Setup.zip'"
echo.
echo ============================================================
echo   HOAN TAT!
echo   - Thu muc chay truc tiep : %~dp0Release-Package\ThemisOJ.exe
echo   - File nen cai dat (ZIP) : %~dp0ThemisOJ-Setup.zip
echo ============================================================
pause
