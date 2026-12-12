$ErrorActionPreference = 'Stop'

$repository = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repository 'Fukumieki.Desktop.csproj'
$versionOutput = & dotnet msbuild $project -nologo -getProperty:Version
if ($LASTEXITCODE -ne 0) {
    throw 'MSBuild could not read the project version.'
}

$version = ([string]($versionOutput | Select-Object -Last 1)).Trim()
if (!$version -or $version.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) {
    throw "Invalid version for an archive name: '$version'."
}

Add-Type -AssemblyName System.IO.Compression.FileSystem

$runtime = 'win-x64'
$archiveBaseName = "Fukumieki-$version-$runtime"
$packages = @(
    @{ Name = $archiveBaseName; SelfContained = 'true' },
    @{ Name = "$archiveBaseName-dotnet10-required"; SelfContained = 'false' }
)

$outputDirectory = Join-Path $repository 'bin/releases'
$scratchRoot = (New-Item -ItemType Directory -Force -Path (Join-Path $repository 'obj')).FullName
$scratchName = "package-release-$([Guid]::NewGuid().ToString('N'))"
$scratchDirectory = (New-Item -ItemType Directory -Path (Join-Path $scratchRoot $scratchName)).FullName

try {
    foreach ($package in $packages) {
        $publishDirectory = Join-Path $scratchDirectory $package.Name
        $archive = Join-Path $scratchDirectory "$($package.Name).zip"

        & dotnet publish $project -c Release -r $runtime --self-contained $package.SelfContained `
            -p:DebugType=None -p:DebugSymbols=false -o $publishDirectory
        if ($LASTEXITCODE -ne 0) {
            throw "Publishing $($package.Name) failed with exit code $LASTEXITCODE."
        }

        [IO.Compression.ZipFile]::CreateFromDirectory(
            $publishDirectory, $archive, [IO.Compression.CompressionLevel]::Optimal, $true)
    }

    New-Item -ItemType Directory -Force -Path $outputDirectory | Out-Null
    foreach ($package in $packages) {
        $archiveName = "$($package.Name).zip"
        $destination = Join-Path $outputDirectory $archiveName
        Move-Item -LiteralPath (Join-Path $scratchDirectory $archiveName) -Destination $destination -Force
        Write-Output $destination
    }
}
finally {
    $resolvedScratch = (Resolve-Path -LiteralPath $scratchDirectory).Path
    if ($resolvedScratch.StartsWith($scratchRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path -Leaf $resolvedScratch) -eq $scratchName) {
        Remove-Item -LiteralPath $resolvedScratch -Recurse -Force
    }
}
