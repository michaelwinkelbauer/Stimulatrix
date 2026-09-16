[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+([-.][0-9A-Za-z.-]+)?$')]
    [string]$Version,

    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$solutionPath = Join-Path $repositoryRoot 'XYImagerWinForms.sln'
$buildOutput = Join-Path $repositoryRoot 'XYImagerWinForms\bin\x86\Release'
$artifactRoot = Join-Path $repositoryRoot 'artifacts'
$packageName = "Stimulatrix-$Version-Windows-x86"
$stagingPath = Join-Path $artifactRoot $packageName
$zipPath = Join-Path $artifactRoot ($packageName + '.zip')
$checksumPath = $zipPath + '.sha256'

$artifactRootFull = [IO.Path]::GetFullPath($artifactRoot).TrimEnd('\')
$stagingPathFull = [IO.Path]::GetFullPath($stagingPath)
if (-not $stagingPathFull.StartsWith($artifactRootFull + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "Unsafe staging path outside the artifacts directory: $stagingPathFull"
}

if (-not $SkipBuild) {
    $msbuild = Get-Command msbuild.exe -ErrorAction SilentlyContinue
    if (-not $msbuild) {
        throw 'MSBuild was not found on PATH. Build Release|x86 in Visual Studio, then rerun with -SkipBuild.'
    }

    & $msbuild.Source $solutionPath /t:Rebuild /p:Configuration=Release /p:Platform=x86 /restore /nologo
    if ($LASTEXITCODE -ne 0) { throw "MSBuild failed with exit code $LASTEXITCODE." }
}

$executable = Join-Path $buildOutput 'XYImagerWinForms.exe'
if (-not (Test-Path -LiteralPath $executable)) {
    throw "Release executable not found: $executable"
}

if (Test-Path -LiteralPath $stagingPath) { Remove-Item -LiteralPath $stagingPath -Recurse -Force }
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
if (Test-Path -LiteralPath $checksumPath) { Remove-Item -LiteralPath $checksumPath -Force }

New-Item -ItemType Directory -Path $stagingPath -Force | Out-Null
Get-ChildItem -LiteralPath $buildOutput -File |
    Where-Object { $_.Extension -ne '.pdb' } |
    Copy-Item -Destination $stagingPath -Force
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'LICENSE') -Destination $stagingPath
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'NOTICE.md') -Destination $stagingPath
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'AUTHORS.md') -Destination $stagingPath
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'CITATION.cff') -Destination $stagingPath
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'THIRD_PARTY_NOTICES.md') -Destination $stagingPath
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'THIRD_PARTY_LICENSES') -Destination $stagingPath -Recurse
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'firmware') -Destination $stagingPath -Recurse

$commit = (git -C $repositoryRoot rev-parse HEAD).Trim()
$files = Get-ChildItem -LiteralPath $stagingPath -Recurse -File | Sort-Object FullName
$manifestPath = Join-Path $stagingPath 'MANIFEST.sha256'
$manifestLines = foreach ($file in $files) {
    $relative = $file.FullName.Substring($stagingPath.Length + 1).Replace('\', '/')
    $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $relative"
}
$manifestLines += "git_commit  $commit"
Set-Content -LiteralPath $manifestPath -Value $manifestLines -Encoding UTF8

Compress-Archive -LiteralPath $stagingPath -DestinationPath $zipPath -CompressionLevel Optimal
$zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath $checksumPath -Value "$zipHash  $([IO.Path]::GetFileName($zipPath))" -Encoding ASCII

Write-Output "Release package: $zipPath"
Write-Output "SHA-256 file:   $checksumPath"
Write-Output "Git commit:      $commit"
