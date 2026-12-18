#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Archive
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$run = Join-Path $repo ('dist/setup-regression-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)

$extracted = Join-Path $run '安装包 [测试]'
Expand-Archive -LiteralPath $Archive -DestinationPath $extracted
$package = Join-Path $extracted 'OniResourceBalance'

function Run-Launcher([string] $GameData, [string] $LogName, [int] $ExpectedExit = 0) {
    # Match opening setup.cmd without a package path, from a different working directory.
    Push-Location -LiteralPath $run
    try {
        '' | & (Join-Path $package 'setup.cmd') -GameUserDirectory $GameData |
            Tee-Object -FilePath (Join-Path $run "$LogName.txt") | Out-Host
        if ($LASTEXITCODE -ne $ExpectedExit) {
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
    @(Get-ChildItem -LiteralPath $freshMods -File -Filter '*.bak').Count -ne 0) {
    throw 'Repeating installation rewrote the existing registration or made an unnecessary backup.'
}

$settings = Get-Content -LiteralPath $freshSettings -Raw | ConvertFrom-Json
$settings.mods[0].enabled = $false
$settings.mods[0].enabledForDlc = @()
$settings.mods += [pscustomobject]@{ label = [pscustomobject]@{ id = 'UnrelatedMod'; distribution_platform = 1 }; enabled = $false }
ConvertTo-Json -InputObject $settings -Depth 12 | Set-Content -LiteralPath $freshSettings -Encoding utf8
$before = (Get-FileHash -LiteralPath $freshSettings).Hash
Run-Launcher $fresh 'enable'
Assert-Installed $fresh
$backups = @(Get-ChildItem -LiteralPath $freshMods -File -Filter 'mods.json.OniResourceBalance-*.bak')
$reopened = Get-Content -LiteralPath $freshSettings -Raw | ConvertFrom-Json
if ($backups.Count -ne 1 -or (Get-FileHash -LiteralPath $backups[0].FullName).Hash -ne $before -or
    @($reopened.mods | Where-Object { $_.label.id -ceq 'UnrelatedMod' -and $_.enabled -eq $false }).Count -ne 1) {
    throw 'Enabling the mod changed another registration or lost the settings backup.'
}

$occupied = Join-Path $run '非空目录'
$target = Join-Path $occupied 'mods/Local/OniResourceBalance'
[void][IO.Directory]::CreateDirectory($target)
$marker = Join-Path $target 'mod_info.yaml'
[IO.File]::WriteAllText($marker, 'version: 0.1.0')
Run-Launcher $occupied 'occupied' 1
if ([IO.File]::ReadAllText($marker) -cne 'version: 0.1.0' -or
    @(Get-ChildItem -LiteralPath $target -Force).Count -ne 1 -or (Test-Path -LiteralPath (Join-Path $occupied 'mods/mods.json'))) {
    throw 'Installer modified an occupied destination.'
}

$invalid = Join-Path $run '不完整的安装包'
[IO.File]::AppendAllText((Join-Path $package 'mod.yaml'), "# invalid")
Run-Launcher $invalid 'invalid' 1
if (Test-Path -LiteralPath $invalid) { throw 'A corrupted payload reached the game directory.' }
Write-Host '安装和启用回归通过。'
Get-Item -LiteralPath $run
