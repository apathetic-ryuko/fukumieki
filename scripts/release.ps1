#Requires -Version 7.0
[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName = 'Text')]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('\A(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)\z')]
    [string]$Version,

    [Parameter(Mandatory, ParameterSetName = 'Text')]
    [ValidateNotNullOrEmpty()]
    [string]$Notes,

    [Parameter(Mandatory, ParameterSetName = 'File')]
    [string]$NotesFile
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot

function Invoke-Git([string[]]$Arguments) {
    & git @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Git $($Arguments[0]) failed with exit code $LASTEXITCODE." }
}

function Get-ReleaseToken([string]$RepositoryId) {
    $token = $env:GH_TOKEN
    if (!$token) { $token = $env:GITHUB_TOKEN }
    if (!$token) {
        $credential = @("url=https://github.com/$RepositoryId.git", '') |
            git -c credential.interactive=false credential fill
        $status = $LASTEXITCODE
        $password = $credential | Where-Object { $_.StartsWith('password=') } | Select-Object -First 1
        if ($status -ne 0 -or !$password) {
            throw 'Sign in to GitHub with your Git credential helper or provide GH_TOKEN for this session.'
        }
        $token = $password.Substring('password='.Length)
    }
    ConvertTo-SecureString -String $token -AsPlainText -Force
}

function Read-ProjectVersion([string]$Root) {
    [xml]$project = Get-Content -Raw -LiteralPath (Join-Path $Root 'Fukumieki.Desktop.csproj')
    [version]($project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText)
}

function Set-ProjectVersion([string]$Root, [string]$Target) {
    $path = Join-Path $Root 'Fukumieki.Desktop.csproj'
    $manifest = Join-Path $Root 'app.manifest'
    $projectText = [IO.File]::ReadAllText($path)
    $manifestText = [IO.File]::ReadAllText($manifest)
    $projectPattern = '(?<=<Version>)\d+\.\d+\.\d+(?=</Version>)'
    $manifestPattern = '(?<=<assemblyIdentity name="Fukumieki" version=")\d+\.\d+\.\d+\.\d+(?=")'
    if ([regex]::Matches($projectText, $projectPattern).Count -ne 1 -or
        [regex]::Matches($manifestText, $manifestPattern).Count -ne 1) {
        throw 'Expected one project version and one Windows manifest identity version.'
    }
    [IO.File]::WriteAllText($path, ($projectText -replace $projectPattern, $Target))
    [IO.File]::WriteAllText($manifest, ($manifestText -replace $manifestPattern, "$Target.0"))
}

function Assert-ReleaseAsset($Asset, $Archive) {
    if ($Asset.name -cne $Archive.Name -or $Asset.state -ne 'uploaded' -or
        $Asset.size -ne $Archive.Length -or $Asset.digest -ne $Archive.Digest) {
        throw "GitHub did not return the expected size and SHA-256 for $($Archive.Name)."
    }
}

function Get-VerifiedArchives([string]$Target, [string]$Scratch, [string]$PackageDirectory) {
    $archives = @(
        @{ Name = "Fukumieki-$Target-win-x64.zip"; SelfContained = $true },
        @{ Name = "Fukumieki-$Target-win-x64-dotnet10-required.zip"; SelfContained = $false }
    )
    $inspection = Join-Path $Scratch 'inspection'
    foreach ($archive in $archives) {
        $file = Get-Item -LiteralPath (Join-Path $PackageDirectory $archive.Name)
        Expand-Archive -LiteralPath $file.FullName -DestinationPath $inspection
        $app = Join-Path $inspection $file.BaseName
        $assembly = Get-Item -LiteralPath (Join-Path $app 'fukumieki.dll')
        $runtime = Get-Content -Raw -LiteralPath (Join-Path $app 'fukumieki.runtimeconfig.json') | ConvertFrom-Json
        $frameworks = if ($archive.SelfContained) { $runtime.runtimeOptions.includedFrameworks } else { $runtime.runtimeOptions.framework }
        $framework = $frameworks | Where-Object name -eq 'Microsoft.NETCore.App'
        if ($assembly.VersionInfo.FileVersion -ne "$Target.0" -or
            !(Test-Path -LiteralPath (Join-Path $app 'fukumieki.exe') -PathType Leaf) -or
            (Test-Path -LiteralPath (Join-Path $app 'coreclr.dll') -PathType Leaf) -ne $archive.SelfContained -or
            $framework.version -notlike '10.0.*') {
            throw "Unexpected application version or .NET runtime in $($archive.Name)."
        }
        $archive.Path = $file.FullName
        $archive.Length = $file.Length
        $archive.Digest = 'sha256:' + (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $archive
    }
}

if ($PSCmdlet.ParameterSetName -eq 'File') { $Notes = Get-Content -Raw -LiteralPath $NotesFile }
if ([string]::IsNullOrWhiteSpace($Notes)) { throw 'Enter a short list of changes for the release.' }
$Notes = $Notes.TrimEnd() -replace '\r\n', [string][char]10
$null = [version]$Version

Push-Location -LiteralPath $repository
try {
    if ((Invoke-Git @('branch', '--show-current')) -ne 'main') { throw 'Run this release from the main branch.' }
    $githubOrigin = '\A(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([a-zA-Z0-9-]+/[a-zA-Z0-9_.-]+?)(?:\.git)?\z'
    $origin = Invoke-Git @('remote', 'get-url', 'origin')
    $pushOrigin = Invoke-Git @('remote', 'get-url', '--push', 'origin')
    $address = [regex]::Match($origin, $githubOrigin)
    if (!$address.Success -or $address.Groups[1].Value -ne [regex]::Match($pushOrigin, $githubOrigin).Groups[1].Value) {
        throw 'Both fetch and push URLs of origin must point to the same GitHub repository.'
    }
    $repositoryId = $address.Groups[1].Value
    if ([version]$Version -lt (Read-ProjectVersion $repository)) { throw 'The release version is below the project version.' }

    if (!$PSCmdlet.ShouldProcess("$repositoryId main / $Version", 'Commit all local changes, push the tag and publish both Windows ZIPs')) {
        Invoke-Git @('status', '--short')
        return
    }

    $api = "https://api.github.com/repos/$repositoryId"
    $http = @{
        Headers = @{ Accept = 'application/vnd.github+json'; 'X-GitHub-Api-Version' = '2026-03-10' }
        Authentication = 'Bearer'
        Token = Get-ReleaseToken $repositoryId
        TimeoutSec = 180
        MaximumRedirection = 0
    }
    $remoteRepository = Invoke-RestMethod @http -Uri $api
    if ($remoteRepository.permissions.push -eq $false) { throw 'The GitHub credential lacks write access to this repository.' }

    $tagRef = "refs/tags/$Version"
    $remoteRefs = Invoke-Git @('ls-remote', 'origin', 'refs/heads/main', $tagRef, "$tagRef^{}")
    $refs = @{}
    foreach ($line in $remoteRefs) {
        $hash, $ref = $line.Split([char]9)
        $refs[$ref] = $hash
    }
    $remoteTag = $refs["$tagRef^{}"] ?? $refs[$tagRef]
    $remoteMain = $refs['refs/heads/main']
    $knownTag = Invoke-Git @('tag', '--list', $Version)
    if ($remoteTag -and !$knownTag) {
        Invoke-Git @('fetch', 'origin', 'tag', $Version)
        $knownTag = $Version
    }
    if (!$remoteTag -and $remoteMain) {
        & git merge-base --is-ancestor $remoteMain HEAD
        if ($LASTEXITCODE -ne 0) { throw 'The remote main branch contains changes missing from local main. Sync main before releasing.' }
    }

    if (!$knownTag) {
        Set-ProjectVersion $repository $Version
        & dotnet test tests/Fukumieki.Tests.csproj
        if ($LASTEXITCODE -ne 0) { throw 'The release tests failed.' }
        Invoke-Git @('add', '-A')
        Invoke-Git @('-c', 'core.whitespace=cr-at-eol', 'diff', '--cached', '--check')
        if (Invoke-Git @('diff', '--cached', '--name-only')) {
            Invoke-Git @('commit', '-m', "Release Fukumieki $Version")
        }
        Invoke-Git @('tag', '-a', $Version, '-m', "Fukumieki $Version")
    }

    $commit = Invoke-Git @('rev-parse', "$tagRef^{commit}")
    if ($remoteTag -and $remoteTag -ne $commit) {
        throw "The local and remote tags for $Version point to different commits."
    }
    if (!$remoteTag) {
        & git merge-base --is-ancestor $commit HEAD
        if ($LASTEXITCODE -ne 0) { throw "Tag $Version is not on local main." }
    }

    $releases = Invoke-RestMethod @http -Uri "$api/releases?per_page=100"
    $release = $releases | Where-Object tag_name -eq $Version | Select-Object -First 1
    if ($release -and !$release.draft) {
        Write-Output $release.html_url
        return
    }
    if ($release -and ($release.body -cne $Notes -or $release.prerelease)) {
        throw "A draft for $Version already exists with different notes or release settings."
    }

    $scratch = [IO.Directory]::CreateTempSubdirectory('fukumieki-release-').FullName
    try {
        $output = Join-Path $repository 'bin/releases'
        if (!$release -or !$release.assets.Count) {
            $source = Join-Path $scratch 'source'
            $snapshot = Join-Path $scratch 'source.zip'
            Invoke-Git @('archive', '--format=zip', "--output=$snapshot", $tagRef)
            Expand-Archive -LiteralPath $snapshot -DestinationPath $source
            [xml]$manifest = Get-Content -Raw -LiteralPath (Join-Path $source 'app.manifest')
            if ((Read-ProjectVersion $source) -ne [version]$Version -or $manifest.assembly.assemblyIdentity.version -ne "$Version.0") {
                throw "Tag $Version has a different project or Windows manifest version."
            }
            & (Join-Path $source 'scripts/package-release.ps1') | Write-Host
            $archives = @(Get-VerifiedArchives $Version $scratch (Join-Path $source 'bin/releases'))
            New-Item -ItemType Directory -Force -Path $output | Out-Null
            foreach ($archive in $archives) {
                Copy-Item -LiteralPath $archive.Path -Destination $output
                $archive.Path = Join-Path $output $archive.Name
            }
        } else {
            $archives = @(Get-VerifiedArchives $Version $scratch $output)
        }

        if (!$remoteTag) {
            Invoke-Git @('push', '--atomic', 'origin', ($commit + ':refs/heads/main'), ($tagRef + ':' + $tagRef))
        }
        if (!$release) {
            $data = @{
                tag_name = $Version
                target_commitish = $commit
                name = "Fukumieki $Version"
                body = $Notes
                draft = $true
                prerelease = $false
            } |
                ConvertTo-Json -Compress
            $release = Invoke-RestMethod @http -Method Post -Uri "$api/releases" -ContentType 'application/json; charset=utf-8' -Body $data
        }

        $upload = "https://uploads.github.com/repos/$repositoryId/releases/$($release.id)/assets"
        if (!$release.draft -or $release.tag_name -ne $Version -or
            ($release.upload_url -replace '\{.*$','') -cne $upload) {
            throw 'GitHub returned an unexpected draft or asset upload URL.'
        }
        foreach ($archive in $archives) {
            $asset = $release.assets | Where-Object name -ceq $archive.Name | Select-Object -First 1
            if (!$asset) {
                $uploadUri = "$($upload)?name=$([Uri]::EscapeDataString($archive.Name))"
                $asset = Invoke-RestMethod @http -Method Post -Uri $uploadUri -InFile $archive.Path -ContentType 'application/zip'
            }
            Assert-ReleaseAsset $asset $archive
            Write-Host "$($archive.Name) $($archive.Digest)"
        }
        $draft = Invoke-RestMethod @http -Uri "$api/releases/$($release.id)"
        if (!$draft.draft -or $draft.body -cne $Notes -or $draft.assets.Count -ne $archives.Count) {
            throw 'The draft changed or contains unexpected attachments.'
        }
        foreach ($archive in $archives) {
            Assert-ReleaseAsset ($draft.assets | Where-Object name -ceq $archive.Name) $archive
        }
        $published = Invoke-RestMethod @http -Method Patch -Uri "$api/releases/$($release.id)" -ContentType 'application/json' -Body '{"draft":false}'
        if ($published.draft -or !$published.published_at -or $published.tag_name -ne $Version) { throw 'GitHub did not confirm publication.' }
        Write-Output $published.html_url
    } finally {
        $resolvedScratch = (Resolve-Path -LiteralPath $scratch).Path
        if ($resolvedScratch -eq $scratch -and (Split-Path -Leaf $resolvedScratch).StartsWith('fukumieki-release-')) {
            Remove-Item -LiteralPath $resolvedScratch -Recurse -Force
        }
    }
} finally {
    Pop-Location
}
