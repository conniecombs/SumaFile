@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem Use the built files and a separate profile beside the project. No installation is needed.
set "SF_BUILD=%~dp0dist\winui\payload"
set "SF_LOCAL=%~dp0.sumafile-local"
if not exist "%SF_BUILD%\SumaFile.exe" goto needbuild
if not exist "%SF_BUILD%\simplefile-service.exe" goto needbuild
set "SIMPLEFILE_SERVICE_PATH=%SF_BUILD%\simplefile-service.exe"
set "SIMPLEFILE_APP_DATA_DIR=%SF_LOCAL%\profile"
set "SIMPLEFILE_METADATA_DB=%SIMPLEFILE_APP_DATA_DIR%\metadata.db"
set "SUMAFILE_PLUGIN_ROOTS="
set "SUMAFILE_PLUGIN_PACKAGE_ROOT=%SF_LOCAL%\plugins"
set "WEBVIEW2_USER_DATA_FOLDER=%SF_LOCAL%\webview"
set "SUMAFILE_PLUGIN_DATA_ROOT=%SF_LOCAL%\plugins-data"
set "SUMAFILE_PLUGIN_APPROVALS_PATH=%SIMPLEFILE_APP_DATA_DIR%\plugin-approvals.json"
set "SUMAFILE_PLUGIN_LOG_PATH=%SF_LOCAL%\plugins.log"
set "TEMP=%SF_LOCAL%\temp"
set "TMP=%TEMP%"
if not exist "%SIMPLEFILE_APP_DATA_DIR%\" mkdir "%SIMPLEFILE_APP_DATA_DIR%"
if not exist "%SUMAFILE_PLUGIN_PACKAGE_ROOT%\" mkdir "%SUMAFILE_PLUGIN_PACKAGE_ROOT%"
if not exist "%SUMAFILE_PLUGIN_DATA_ROOT%\" mkdir "%SUMAFILE_PLUGIN_DATA_ROOT%"
if not exist "%TEMP%\" mkdir "%TEMP%"
if not exist "%SIMPLEFILE_APP_DATA_DIR%\" goto cannotwrite
if not exist "%SUMAFILE_PLUGIN_PACKAGE_ROOT%\" goto cannotwrite
if not exist "%SUMAFILE_PLUGIN_DATA_ROOT%\" goto cannotwrite
if not exist "%TEMP%\" goto cannotwrite
start "SumaFile" /D "%SF_BUILD%" "%SF_BUILD%\SumaFile.exe"
exit /b %errorlevel%

:needbuild
echo The local build is missing. Run npm run release:build from the project folder first.
pause
exit /b 1

:cannotwrite
echo Cannot create the local profile. Check write access to "%SF_LOCAL%".
pause
exit /b 1
