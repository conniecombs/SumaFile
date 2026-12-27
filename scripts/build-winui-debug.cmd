@echo off
rem Avoid a second cmd.exe lookup on hosts with a long developer PATH.
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0build-winui-debug.ps1" %*
exit /b %errorlevel%
