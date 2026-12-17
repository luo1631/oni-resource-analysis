#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Archive,
    [string] $PreviousArchive,
    [switch] $AllowReplacement
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$run = Join-Path $repo ('dist/setup-regression-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)
$windowsPowerShell = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
$extracted = Join-Path $run '安装包 [测试]'
Expand-Archive -LiteralPath $Archive -DestinationPath $extracted
$package = Join-Path $extracted 'OniResourceBalance'

function Run-Launcher([string] $GameData, [string] $LogName, [switch] $Replace) {
    $extra = @()
    if ($Replace) { $extra += '-AllowReplacement' }
    # Match opening setup.cmd without a package path, from a different working directory.
    Push-Location -LiteralPath $run
    try {
        '' | & (Join-Path $package 'setup.cmd') -GameUserDirectory $GameData @extra |
            Tee-Object -FilePath (Join-Path $run "$LogName.txt") | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "setup.cmd exited with $LASTEXITCODE in $LogName."
        }
    } finally {
        Pop-Location
    }
}

function Assert-Installed([string] $GameData) {
    $mods = Join-Path $GameData 'mods'
    $installed = Join-Path $mods 'Local/OniResourceBalance'
    foreach ($name in 'OniResourceBalance.dll', 'mod.yaml', 'mod_info.yaml', 'build-info.json') {
        if ((Get-FileHash -LiteralPath (Join-Path $package $name)).Hash -cne
            (Get-FileHash -LiteralPath (Join-Path $installed $name)).Hash) {
            throw "Installed $name differs from the package."
        }
    }
    $settings = Get-Content -LiteralPath (Join-Path $mods 'mods.json') -Raw | ConvertFrom-Json
    $enabled = @($settings.mods | Where-Object { $_.label.distribution_platform -eq 0 -and $_.label.id -ceq 'OniResourceBalance' })
    if ($enabled.Count -ne 1 -or $enabled[0].staticID -cne 'OniResourceBalance' -or
        $enabled[0].status -ne 1 -or $enabled[0].enabled -ne $true -or
        '' -cnotin $enabled[0].enabledForDlc -or 'EXPANSION1_ID' -cnotin $enabled[0].enabledForDlc) {
        throw 'Expected one enabled local registration in both game modes.'
    }
}

Write-Host "安装回归记录 $run"
$fresh = Join-Path $run '新档案 [测试]'
Run-Launcher $fresh 'fresh'
Assert-Installed $fresh
$freshMods = Join-Path $fresh 'mods'
$freshSettings = Join-Path $freshMods 'mods.json'
$freshHash = (Get-FileHash -LiteralPath $freshSettings).Hash
Run-Launcher $fresh 'repeat'
Assert-Installed $fresh
if ($freshHash -cne (Get-FileHash -LiteralPath $freshSettings).Hash -or
    @(Get-ChildItem -LiteralPath $freshMods -File -Filter '*.bak').Count -ne 0 -or
    @(Get-ChildItem -LiteralPath $freshMods -Directory -Filter 'OniResourceBalance-*-backup-*').Count -ne 0) {
    throw 'Repeating installation rewrote the existing registration or made an unnecessary backup.'
}

if ($PreviousArchive) {
    $previousExtracted = Join-Path $run '旧安装包 [测试]'
    Expand-Archive -LiteralPath $PreviousArchive -DestinationPath $previousExtracted
    $previous = Join-Path $previousExtracted 'OniResourceBalance'
    $upgrade = Join-Path $run '升级档案 [测试]'
    & $windowsPowerShell -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $previous 'setup.ps1') `
        -GameUserDirectory $upgrade -PackageDirectory $previous | Tee-Object -FilePath (Join-Path $run 'previous.txt') | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "The older fixture did not install. Exit code $LASTEXITCODE."
    }

    $upgradeMods = Join-Path $upgrade 'mods'
    $configPath = Join-Path $upgradeMods 'mods.json'
    $settings = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    $settings.mods[0].enabled = $false
    $settings.mods += [pscustomobject]@{ label = [pscustomobject]@{ id = 'UnrelatedMod'; distribution_platform = 1 }; enabled = $false }
    ConvertTo-Json -InputObject $settings -Depth 12 | Set-Content -LiteralPath $configPath -Encoding utf8
    $oldConfigHash = (Get-FileHash -LiteralPath $configPath).Hash
    if ($AllowReplacement) {
        $before = Join-Path $upgradeMods 'Local/OniResourceBalance/OniResourceBalance.dll'
        $digest = (Get-FileHash -LiteralPath $before).Hash
        '' | & (Join-Path $package 'setup.cmd') -GameUserDirectory $upgrade 2>&1 |
            Out-File -LiteralPath (Join-Path $run 'blocked.txt')
        if ($LASTEXITCODE -eq 0 -or (Get-FileHash -LiteralPath $before).Hash -cne $digest -or
            (Get-FileHash -LiteralPath $configPath).Hash -cne $oldConfigHash -or
            !(Select-String -LiteralPath (Join-Path $run 'blocked.txt') -SimpleMatch 'AllowReplacement' -Quiet)) {
            throw 'A downgrade must be refused before changing the installed mod or its settings.'
        }
    }
    Run-Launcher $upgrade 'upgrade' -Replace:$AllowReplacement
    Assert-Installed $upgrade
    $backups = @(Get-ChildItem -LiteralPath $upgradeMods -Directory -Filter 'OniResourceBalance-*-backup-*')
    $settingsBackups = @(Get-ChildItem -LiteralPath $upgradeMods -File -Filter 'mods.json.OniResourceBalance-*.bak')
    $reopened = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($backups.Count -ne 1 -or $settingsBackups.Count -ne 1 -or
        (Get-FileHash -LiteralPath (Join-Path $backups[0].FullName 'build-info.json')).Hash -cne
            (Get-FileHash -LiteralPath (Join-Path $previous 'build-info.json')).Hash -or
        (Get-FileHash -LiteralPath $settingsBackups[0].FullName).Hash -cne $oldConfigHash -or
        @($reopened.mods | Where-Object { $_.label.id -ceq 'UnrelatedMod' -and $_.enabled -eq $false }).Count -ne 1) {
        throw 'Upgrade lost the previous payload, configuration backup, or unrelated registration.'
    }
}

Write-Host '安装和启用回归通过。'
Get-Item -LiteralPath $run
