@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem npm can pass a PATH longer than cmd.exe can search. Keep the original
rem environment for Node, Cargo and dotnet, and try known installs by path.
for %%P in (pwsh.exe) do set "SF_PWSH=%%~$PATH:P"
if not defined SF_PWSH if exist "%ProgramFiles%\PowerShell\7\pwsh.exe" set "SF_PWSH=%ProgramFiles%\PowerShell\7\pwsh.exe"
if not defined SF_PWSH if exist "%LocalAppData%\Microsoft\WindowsApps\pwsh.exe" set "SF_PWSH=%LocalAppData%\Microsoft\WindowsApps\pwsh.exe"
if not defined SF_PWSH (
    echo PowerShell 7 is required. Install pwsh.exe and make it available on PATH. 1>&2
    exit /b 1
)
"%SF_PWSH%" -NoProfile %*
exit /b %errorlevel%
