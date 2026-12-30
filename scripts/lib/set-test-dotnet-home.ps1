#requires -Version 7
param([Parameter(Mandatory)][string] $WorkRoot)

# Every disposable CLI home looks like a first run. Keep the SDK from
# registering a soon-to-be-deleted tools directory in the user's PATH
# or creating a development certificate in the user's certificate store.
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_HOME = Join-Path $WorkRoot 'dotnet'
