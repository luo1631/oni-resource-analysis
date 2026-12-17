#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $ManagedDir,
    [string] $OutputDirectory = (Join-Path $PSScriptRoot 'dist/OniResourceBalance'),
    [string] $ValidationSource,
    [switch] $Release
)

$ErrorActionPreference = 'Stop'
$managed = (Resolve-Path -LiteralPath $ManagedDir).Path
$sourceRoot = Join-Path $PSScriptRoot 'src'
$packagingRoot = Join-Path $PSScriptRoot 'packaging'
$packageFiles = @('mod.yaml', 'mod_info.yaml', 'setup.cmd', 'setup.ps1', 'README.md')
$documents = @('LICENSE', 'NOTICE.md')
$metadata = [IO.File]::ReadAllText((Join-Path $packagingRoot 'mod_info.yaml'))
if ($metadata -notmatch '(?m)^version:\s*([0-9]+\.[0-9]+\.[0-9]+)\s*$') {
    throw 'Invalid mod version in mod_info.yaml.'
}
$version = $Matches[1]
$commit = $null
$dirty = $null
if (Get-Command git -ErrorAction SilentlyContinue) {
    $gitRoot = & git -C $PSScriptRoot rev-parse --show-toplevel 2>$null
    if ($LASTEXITCODE -eq 0 -and [IO.Path]::GetFullPath($gitRoot) -eq [IO.Path]::GetFullPath($PSScriptRoot)) {
        $commit = & git -C $PSScriptRoot rev-parse HEAD 2>$null
        if ($LASTEXITCODE -ne 0) {
            $commit = $null
        }
        $dirty = [bool](& git -C $PSScriptRoot status --porcelain=v1 --untracked-files=all -- src packaging build.ps1 publish-local.ps1 LICENSE NOTICE.md)
        if ($LASTEXITCODE -ne 0) {
            throw 'Could not read the source worktree status.'
        }
    }
}
if ($Release -and (!$commit -or $dirty -or $ValidationSource)) {
    throw 'A release build needs committed build inputs and no validation source.'
}
$assemblies = @(
    'mscorlib.dll'
    'System.dll'
    'System.Core.dll'
    'netstandard.dll'
    'System.Runtime.dll'
    'Assembly-CSharp.dll'
    'Assembly-CSharp-firstpass.dll'
    '0Harmony.dll'
    'UnityEngine.CoreModule.dll'
    'UnityEngine.UIModule.dll'
    'UnityEngine.TextRenderingModule.dll'
    'UnityEngine.UI.dll'
    'Unity.TextMeshPro.dll'
)

[Microsoft.CodeAnalysis.MetadataReference[]] $references = foreach ($file in $assemblies) {
    $path = Join-Path $managed $file
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Missing game assembly: $path"
    }
    [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($path)
}

$sourceFiles = @(Get-ChildItem -LiteralPath $sourceRoot -Filter '*.cs' -File -Recurse | Sort-Object Name, FullName)
[Microsoft.CodeAnalysis.SyntaxTree[]] $sources = foreach ($file in $sourceFiles) {
        [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText(
            [IO.File]::ReadAllText($file.FullName).Replace("`r`n", "`n"),
            [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::Default,
            $file.Name
        )
}
# Keep the assembly binding stable for saves. File properties follow the mod manifest.
$attributes = @"
[assembly: System.Reflection.AssemblyFileVersion("$version.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("$version")]
"@
$sources += [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText(
    $attributes, [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::Default, 'Version.g.cs'
)
if ($ValidationSource) {
    $validationFile = Get-Item -LiteralPath $ValidationSource
    $sources += [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText(
        [IO.File]::ReadAllText($validationFile.FullName),
        [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::Default,
        $validationFile.Name
    )
}

$options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new(
    [Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary
).WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release).WithDeterministic($true)
$compilation = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create(
    'OniResourceBalance', $sources, $references, $options
)
$gameBuild = $null
$versionType = $compilation.GetTypeByMetadataName('KleiVersion')
if ($versionType) {
    $getMembers = [Microsoft.CodeAnalysis.INamespaceOrTypeSymbol].GetMethod('GetMembers', [type[]]@([string]))
    $versionFields = @($getMembers.Invoke($versionType, @('ChangeList')))
    if ($versionFields.Count -eq 1) {
        $gameBuild = [Microsoft.CodeAnalysis.IFieldSymbol].GetProperty('ConstantValue').GetValue($versionFields[0])
    }
}
if ($Release -and !$gameBuild) {
    throw 'A release build needs the KleiVersion.ChangeList constant from the target game.'
}

function Get-TextDigest([string] $Path) {
    $text = [IO.File]::ReadAllText($Path).Replace("`r`n", "`n")
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text)))
}

$inputFiles = @($sourceFiles.FullName) + @(foreach ($file in $packageFiles) { Join-Path $packagingRoot $file }) +
    @(foreach ($file in $documents + @('build.ps1', 'publish-local.ps1')) { Join-Path $PSScriptRoot $file })
$inputDigests = foreach ($file in $inputFiles) {
    $relative = [IO.Path]::GetRelativePath($PSScriptRoot, $file).Replace('\', '/')
    "$relative $(Get-TextDigest $file)"
}
$sourceHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
    [Text.Encoding]::UTF8.GetBytes($inputDigests -join "`n")))
$referenceHashes = [ordered]@{}
foreach ($file in $assemblies) {
    $referenceHashes[$file] = (Get-FileHash -LiteralPath (Join-Path $managed $file)).Hash
}
$stream = [IO.MemoryStream]::new()
try {
    $resources = $compilation.CreateDefaultWin32Resources($true, $true, $null, $null)
    try {
        $result = $compilation.Emit($stream, $null, $null, $resources, $null, $null, [Threading.CancellationToken]::None)
    } finally {
        $resources.Dispose()
    }
    $result.Diagnostics | Where-Object Severity -ge Warning | ForEach-Object { Write-Host $_.ToString() }
    if (!$result.Success) {
        throw 'Mod compilation failed.'
    }
    $destination = [IO.Directory]::CreateDirectory(
        $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)).FullName
    [IO.File]::WriteAllBytes((Join-Path $destination 'OniResourceBalance.dll'), $stream.ToArray())
    foreach ($file in $packageFiles) {
        Copy-Item -LiteralPath (Join-Path $packagingRoot $file) -Destination $destination
    }
    foreach ($file in $documents) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $destination
    }
    $payload = [ordered]@{}
    foreach ($file in 'OniResourceBalance.dll', 'mod.yaml', 'mod_info.yaml') {
        $payload[$file] = (Get-FileHash -LiteralPath (Join-Path $destination $file)).Hash
    }
    $receipt = [ordered]@{
        schema = 1
        version = $version
        sourceCommit = $commit
        sourceDirty = $dirty
        sourceHash = $sourceHash
        gameBuild = $gameBuild
        compiler = $compilation.GetType().Assembly.GetName().Version.ToString()
        references = $referenceHashes
        payload = $payload
        validationSourceHash = if ($ValidationSource) { Get-TextDigest $validationFile.FullName } else { $null }
    }
    $receipt | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $destination 'build-info.json') -Encoding utf8
    Get-ChildItem -LiteralPath $destination -File | Select-Object Name, Length, FullName
}
finally {
    $stream.Dispose()
}
