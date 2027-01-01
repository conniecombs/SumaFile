#requires -Version 7
# The offline Sandbox and pinned plugin producer need a private Windows host.
# Stage only runtime files and built-in modules, never profiles or host settings.
param([Parameter(Mandatory)][string]$Destination)

$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Use 64-bit PowerShell 7 on Windows.' }
$null = New-Item -ItemType Directory -Path $Destination
$files = @('pwsh.exe', 'pwsh.deps.json', 'pwsh.runtimeconfig.json', 'LICENSE.txt', 'ThirdPartyNotices.txt')
$files += (Get-ChildItem -LiteralPath $PSHOME -Filter '*.dll' -File).Name
foreach ($module in 'CimCmdlets','Microsoft.PowerShell.Host','Microsoft.PowerShell.Management',
        'Microsoft.PowerShell.Security','Microsoft.PowerShell.Utility') {
    $folder = "Modules\$module"
    $null = New-Item -ItemType Directory -Path "$Destination\$folder"
    $files += "$folder\$module.psd1"
}
$files += 'Modules\Microsoft.PowerShell.Security\Security.types.ps1xml'
foreach ($file in $files) {
    $source = Get-Item -LiteralPath "$PSHOME\$file"
    if ($source.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked PowerShell file: $file" }
    [IO.File]::Copy($source.FullName, "$Destination\$file")
}
