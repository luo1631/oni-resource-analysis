#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $GameDirectory,
    [Parameter(Mandatory)] [string] $MoonoExe,
    [Parameter(Mandatory)] [string] $SaveFile,
    [Parameter(Mandatory)] [string] $SettingsTemplate,
    [switch] $Ui,
    [switch] $PlayerLayout,
    [switch] $NarrowOnly,
    [switch] $Supply,
    [switch] $Performance,
    [switch] $Overview,
    [switch] $Advice,
    [switch] $Equipment,
    [switch] $Compare,
    [switch] $Journey,
    [switch] $Stops,
    [switch] $Review,
    [switch] $LeaveOpen,
    [switch] $Operations,
    [switch] $LegacyTrial,
    [ValidateSet('1.1.0','1.2.0')] [string] $LegacyVersion = '1.1.0',
    [switch] $Journal,
    [switch] $Capture,
    [switch] $KeepConversionCache
)

$ErrorActionPreference = 'Stop'
if ([int][bool]$Supply + [int][bool]$Performance + [int][bool]$Overview + [int][bool]$Advice + [int][bool]$Equipment + [int][bool]$Compare + [int][bool]$Journey + [int][bool]$Stops + [int][bool]$Review -gt 1) {
    throw 'Choose one of -Supply, -Performance, -Overview, -Advice, -Equipment, -Journey, -Review, -Stops or -Compare.'
}
if ($Review) { $PlayerLayout = $true }
if ($NarrowOnly) {
    if ($PlayerLayout -or $Overview) { throw 'Use -NarrowOnly for a single compact UI run.' }
    $Ui = $true
}
if ($Supply -or $Performance -or $Overview) { $Ui = $true }
if ($LeaveOpen -and !($PlayerLayout -and ($Compare -or $Journey))) { throw 'Use -LeaveOpen with -PlayerLayout and either -Compare or -Journey.' }
if ($PlayerLayout -or $Advice -or $Equipment -or $Compare -or $Journey -or $Stops) { $Ui = $true }
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$game = (Resolve-Path -LiteralPath $GameDirectory).Path
$player = (Resolve-Path -LiteralPath $MoonoExe).Path
$template = (Resolve-Path -LiteralPath $SettingsTemplate).Path
$seed = (Resolve-Path -LiteralPath $SaveFile).Path
$seedDigest = (Get-FileHash -LiteralPath $seed).Hash

if ($Capture -and !$Ui) { throw 'Capture requires -Ui.' }
if ($Journal -and ($Ui -or $Operations -or $LegacyTrial)) { throw 'Use -Journal alone with a daytime save.' }
if ($Ui -and $Operations) { throw 'Choose either -Ui or -Operations.' }
if ($LegacyTrial -and ($Ui -or $Operations)) { throw 'Use -LegacyTrial alone with -LegacyVersion on a checkpoint.' }
$name = if ($Ui) { 'ui-regression' } elseif ($Operations) { 'operations-regression' } elseif ($Journal) { 'journal-regression' } else { 'native-regression' }
$run = Join-Path $repo ('dist/' + $name + '-' + [Guid]::NewGuid().ToString('N'))
$profile = Join-Path $run 'profile'
$gameData = Join-Path $profile 'Documents/Klei/OxygenNotIncluded'
$modFiles = Join-Path $gameData 'mods/Local/OniResourceBalance'
$saveDirectory = Join-Path $gameData 'save_files/Validation'
$null = [IO.Directory]::CreateDirectory($modFiles)
$null = [IO.Directory]::CreateDirectory($saveDirectory)
$fixture = Join-Path $saveDirectory 'validation.sav'
[IO.File]::Copy($seed, $fixture)
$diagnostic = Join-Path $run 'diagnostic'
$buildArgs = @{
    ManagedDir = Join-Path $game 'OxygenNotIncluded_Data/Managed'
    OutputDirectory = $diagnostic
    ValidationSource = Join-Path $PSScriptRoot $(if ($Ui) { 'UiRegression.cs' } elseif ($Operations) { 'OperationsRegression.cs' } elseif ($Journal) { 'JournalRegression.cs' } else { 'NativeRegression.cs' })
}
& (Join-Path $repo 'build.ps1') @buildArgs | Out-Null
foreach ($file in 'OniResourceBalance.dll', 'mod.yaml', 'mod_info.yaml') {
    [IO.File]::Copy((Join-Path $diagnostic $file), (Join-Path $modFiles $file))
}
[IO.File]::WriteAllText((Join-Path $run 'steam_appid.txt'), '457140')
Write-Host "回归记录 $run"

$basePrefs = [IO.File]::ReadAllText((Join-Path $template 'kplayerprefs.yaml'))
$basePrefs = [regex]::Replace($basePrefs, '(?m)^  (?:AutoResumeSaveFile|SaveFilenameKey/):[^\r\n]*\r?\n', '')
if (!$basePrefs.Contains('strings:')) {
    throw '设置模板缺少 kplayerprefs.yaml 中的 strings 段。'
}
$config = Get-Content -LiteralPath (Join-Path $template 'mods/mods.json') -Raw | ConvertFrom-Json
$config.mods = @($config.mods | Where-Object { $_.staticID -ceq 'OniResourceBalance' -and $_.label.distribution_platform -eq 0 })
if ($config.mods.Count -ne 1) {
    throw '设置模板应包含一条本地 OniResourceBalance 记录。'
}

$phases = if ($NarrowOnly) { 'narrow' } elseif ($PlayerLayout) { 'player' } elseif ($Overview) { 'wide' } elseif ($Ui) { 'narrow', 'wide' } elseif ($Operations) { 'operations' } elseif ($LegacyTrial) { 'legacy' } elseif ($Journal) { 'truth' } else { 'native', 'reload' }
$frames = if ($Operations -or $Journal -or $Compare -or $Review) { '120000' } else { '2400' }
foreach ($phase in $phases) {
    $entry = $fixture
    if ($phase -eq 'reload') {
        $entry = Join-Path $saveDirectory 'reload.sav'
        [IO.File]::Copy((Join-Path $run 'reload.sav'), $entry)
    }
    $portable = $entry.Replace('\', '/')
    $prefs = $basePrefs.Replace('strings:', "strings:$([Environment]::NewLine)  AutoResumeSaveFile: $portable$([Environment]::NewLine)  SaveFilenameKey/: $portable")
    $window = @()
    if ($Ui) {
        if ($PlayerLayout) {
            $width, $height = 2560, 1494
            $prefs = [regex]::Replace($prefs, '(?m)^  UIScalePref: [^\r\n]*\r?\n', '')
            $prefs = $prefs.Replace('floats:', "floats:`n  UIScalePref: 100")
        } else {
            $width, $height = if ($phase -eq 'wide') { 1440, 900 } else { 1024, 576 }
        }
        $prefs = [regex]::Replace($prefs, '(?m)^  ResolutionWidth: \d+', "  ResolutionWidth: $width")
        $prefs = [regex]::Replace($prefs, '(?m)^  ResolutionHeight: \d+', "  ResolutionHeight: $height")
        $prefs = [regex]::Replace($prefs, '(?m)^  FullScreen: \d+', '  FullScreen: 0')
        $window = @('-screen-width', "$width", '-screen-height', "$height", '-screen-fullscreen', '0')
    }
    [IO.File]::WriteAllText((Join-Path $gameData 'kplayerprefs.yaml'), $prefs)
    $config.mod_load_in_progress = $false
    $config.mods[0].enabled = $true
    $config | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath (Join-Path $gameData 'mods/mods.json') -Encoding utf8

    $log = Join-Path $run "$phase.log"
    # Moono sets IgnoreUserInput on --background even when a window is shown.
    $displayArgs = @()
    if (!$LeaveOpen) {
        $displayArgs += @('--background', '--frames', $frames)
        $displayArgs += if ($Capture) { '--no-focus' } else { '--headless' }
    }
    $launchArgs = @{
        FilePath = $player
        ArgumentList = @('--splash', 'none', '--gc', 'low-memory', '--game', ('"{0}"' -f $game),
            '--run-home', ('"{0}"' -f $profile), '--log', ('"{0}"' -f $log), '--no-tweaks-menu') + $displayArgs + $window
        WorkingDirectory = $run
        WindowStyle = if ($LeaveOpen) { 'Normal' } else { 'Hidden' }
        RedirectStandardOutput = Join-Path $run "$phase.stdout"
        RedirectStandardError = Join-Path $run "$phase.stderr"
        Environment = @{ SteamAppId = '457140'; ONI_RESOURCE_TEST_DIRECTORY = $run; ONI_RESOURCE_TEST_PHASE = $phase;
            ONI_RESOURCE_TEST_ADVICE = [int][bool]$Advice; ONI_RESOURCE_TEST_EQUIPMENT = [int][bool]$Equipment;
            ONI_RESOURCE_TEST_JOURNEY = [int][bool]$Journey; ONI_RESOURCE_TEST_STOPS = [int][bool]$Stops;
            ONI_RESOURCE_TEST_REVIEW = [int][bool]$Review;
            ONI_RESOURCE_TEST_COMPARE = [int][bool]$Compare; ONI_RESOURCE_TEST_OPEN = [int][bool]$LeaveOpen;
            ONI_RESOURCE_TEST_CAPTURE = [int][bool]$Capture; ONI_RESOURCE_TEST_SUPPLY = [int][bool]$Supply;
            ONI_RESOURCE_TEST_PERFORMANCE = [int][bool]$Performance; ONI_RESOURCE_TEST_OVERVIEW = [int][bool]$Overview; ONI_RESOURCE_LEGACY_VERSION = $LegacyVersion }
    }
    if ($LeaveOpen -and ($launchArgs.ArgumentList -match '^--(background|input|input-file|headless|no-focus|frames)$')) {
        throw 'Interactive review requires native input and an unrestricted frame count.'
    }
    $process = Start-Process @launchArgs -PassThru
    $done = Join-Path $run "$phase.done"
    if ($LeaveOpen) {
        Write-Host "Interactive player PID $($process.Id)"
        $timeout = [DateTime]::UtcNow.AddMinutes(6)
        while (!(Test-Path -LiteralPath $done) -and !$process.HasExited -and [DateTime]::UtcNow -lt $timeout) {
            Start-Sleep -Milliseconds 500
        }
        if ($process.HasExited) { throw "Player exited before handoff. See $log" }
    } elseif (!$process.WaitForExit($(if ($Operations -or $Journal -or $Compare -or $Review) { 600000 } else { 180000 }))) {
        $process.Kill()
        throw "隔离程序等待超时 $log"
    }
    $evidence = Join-Path $run "$phase.txt"
    if (Test-Path -LiteralPath $evidence) {
        Get-Content -LiteralPath $evidence | Out-Host
    }
    if (!(Test-Path -LiteralPath $done) -or [IO.File]::ReadAllText($done) -cne 'PASS') {
        throw "隔离验证 $phase 未通过，日志位于 $log"
    }
}
if ((Get-FileHash -LiteralPath $seed).Hash -cne $seedDigest) {
    throw '原始存档的哈希发生了变化。'
}
if (($Ui -or $Operations -or $LegacyTrial -or $Journal) -and (Get-FileHash -LiteralPath $fixture).Hash -cne $seedDigest) {
    throw '界面验证使用的存档副本发生了变化。'
}
# Only disposable assemblies in this run's isolated profile. Keep failed runs intact.
if (!$KeepConversionCache -and !$LeaveOpen) {
    $cache = Join-Path $profile 'AppData/Local/Temp/Klei/Oxygen Not Included/oni-moono/conversions'
    if (Test-Path -LiteralPath $cache -PathType Container) {
        $dir = Get-Item -LiteralPath $cache
        $safe = $true
        for ($parent = $dir; $parent.FullName -ne $run; $parent = $parent.Parent) {
            if (!$parent -or $parent.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                $safe = $false
                break
            }
        }
        if ($safe) {
            Get-ChildItem -LiteralPath $cache -File -Filter '*.dll' -Attributes !ReparsePoint |
                ForEach-Object { Remove-Item -LiteralPath $_.FullName -ErrorAction Continue }
        }
    }
}
Get-Item -LiteralPath $run
