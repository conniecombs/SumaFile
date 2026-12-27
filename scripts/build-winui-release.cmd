@echo off
rem With a long PATH, npm's cmd.exe cannot resolve even powershell by name.
rem Windows PowerShell inherits the full environment and resolves the build tools.
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0build-winui-release.ps1" %*
exit /b %errorlevel%
