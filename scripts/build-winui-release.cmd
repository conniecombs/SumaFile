@echo off
"%~dp0run-pwsh.cmd" -ExecutionPolicy Bypass -File "%~dp0build-winui-release.ps1" %*
