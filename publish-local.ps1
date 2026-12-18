#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Archive,
    [string] $PackageDirectory,
    [string] $GameUserDirectory
)

$ErrorActionPreference = 'Stop'
$files = @('OniResourceBalance.dll', 'mod.yaml', 'mod_info.yaml', 'build-info.json',
    'README.md', 'LICENSE', 'NOTICE.md', 'setup.cmd', 'setup.ps1')
$archivePath = (Resolve-Path -LiteralPath $Archive).ProviderPath
if (!$PackageDirectory) {
    $PackageDirectory = Join-Path $PSScriptRoot 'dist/local-package/OniResourceBalance'
}
$package = [IO.Path]::TrimEndingDirectorySeparator(
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PackageDirectory))
$parent = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($package))
if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw "安装包解压路径无效 $package"
}

$staging = $null
try {
    $zip = [IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        if ($zip.Entries.Count -ne $files.Count) { throw '安装包文件数量不符。' }
        $temp = Join-Path $parent.FullName ('.OniResourceBalance-' + [Guid]::NewGuid().ToString('N'))
        $staging = (New-Item -Path $temp -ItemType Directory).FullName
        foreach ($name in $files) {
            $entry = $zip.GetEntry("OniResourceBalance/$name")
            if (!$entry -or !$entry.Length) { throw "安装包缺少文件 $name" }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $staging $name))
        }
    } finally {
        $zip.Dispose()
    }

    if (Test-Path -LiteralPath $package) {
        $existing = Get-Item -LiteralPath $package -Force
        if (!$existing.PSIsContainer -or ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "无法使用解压目录 $package"
        }
        foreach ($name in $files) {
            $file = Get-Item -LiteralPath (Join-Path $package $name) -Force
            if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                (Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath (Join-Path $staging $name)).Hash) {
                throw "解压目录已有其他文件，请用 -PackageDirectory 指定新目录。"
            }
        }
    } else {
        [IO.Directory]::Move($staging, $package)
        $staging = $null
    }

    # Validate the package with the repository's installer, without executing scripts from the ZIP.
    & (Join-Path $PSScriptRoot 'packaging/setup.ps1') -PackageDirectory $package -GameUserDirectory $GameUserDirectory
    if (!$?) { throw '模组安装未完成。' }
} finally {
    if ($staging) {
        foreach ($name in $files) { [IO.File]::Delete((Join-Path $staging $name)) }
        [IO.Directory]::Delete($staging)
    }
}
