#requires -Version 7.2
# Read compiled MSI data without opening an installation session. Dot-source
# after wix-msi.ps1 for the shared Windows Installer automation adapter.
function Read-MsiFeatureTables([string]$MsiPath) {
    $schema = [ordered]@{
        _Tables           = 'Name'
        Feature           = 'Feature','Feature_Parent','Level','Attributes'
        FeatureComponents = 'Feature_','Component_'
        Component         = 'Component','Directory_','Condition'
        Directory         = 'Directory','Directory_Parent','DefaultDir'
        File              = 'Component_','FileName'
        Upgrade           = 'UpgradeCode','VersionMin','VersionMax','Language','Attributes','Remove','ActionProperty'
    }
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $null
    $tables = @{}
    try {
        # msiOpenDatabaseModeReadOnly. Only the fixed schema above supplies SQL.
        $database = Invoke-MsiComMember $installer OpenDatabase InvokeMethod @($MsiPath, 0)
        foreach ($name in $schema.Keys) {
            $columns = @($schema[$name])
            $query = 'SELECT `' + ($columns -join '`,`') + '` FROM `' + $name + '`'
            $view = Invoke-MsiComMember $database OpenView InvokeMethod @($query)
            try {
                Invoke-MsiComMember $view Execute InvokeMethod $null | Out-Null
                $tables[$name] = @(while ($record = Invoke-MsiComMember $view Fetch InvokeMethod $null) {
                    try {
                        $row = @{}
                        for ($i = 0; $i -lt $columns.Count; $i++) {
                            $row[$columns[$i]] = [string](Invoke-MsiComMember $record StringData GetProperty @(($i + 1)))
                        }
                        [pscustomobject]$row
                    } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($record) }
                })
            } finally {
                Invoke-MsiComMember $view Close InvokeMethod $null | Out-Null
                [void][Runtime.InteropServices.Marshal]::ReleaseComObject($view)
            }
        }
    } finally {
        if ($database) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($database) }
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
    }
    $tables.InstallLevel = Get-MsiPropertyValue $MsiPath INSTALLLEVEL
    $tables
}
