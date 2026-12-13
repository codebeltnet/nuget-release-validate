$ErrorActionPreference = 'Stop'

# Genuine nuget.org evidence: a Codebelt package that nuget.org repository-signed after an unsigned upload.
$publishedId = 'Codebelt.Extensions.Xunit'
$publishedVersion = '13.0.0'
# The Codebelt ID prefix is reserved on nuget.org, so this fixture can never be published by anyone else.
$fixtureId = 'Codebelt.Extensions.Xunit.ValidationFixture'
$commit = 'a' * 40

$validator = Join-Path $PSScriptRoot '..' 'validate-nuget-release.cs'
$root = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid())
$fixtures = New-Item -ItemType Directory (Join-Path $root 'fixtures')

function New-FixturePackage {
    param([string] $Id, [string] $Version, [string] $Commit, [string] $Directory)

    $content = New-Item -ItemType Directory (Join-Path $root ([guid]::NewGuid()))
    $repository = if ($Commit) { " commit=""$Commit""" } else { '' }
    "<?xml version=""1.0""?><package xmlns=""http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd""><metadata><id>$Id</id><version>$Version</version><authors>Codebelt</authors><description>Validation fixture.</description><repository type=""git"" url=""https://github.com/codebeltnet/nuget-release-validate""$repository /></metadata></package>" |
        Set-Content -LiteralPath (Join-Path $content "$Id.nuspec")
    New-Item -ItemType Directory $Directory -Force | Out-Null
    [IO.Compression.ZipFile]::CreateFromDirectory($content, (Join-Path $Directory "$Id.$Version.nupkg"))
}

# Reverses NuGet signing: the signature is the last local entry and the last central directory record, so dropping
# both and rebasing the end-of-central-directory record restores the byte-exact unsigned package.
function Remove-PackageSignature {
    param([string] $Path, [string] $Destination)

    $bytes = [IO.File]::ReadAllBytes($Path)
    $eocd = $bytes.Length - 22
    while ([BitConverter]::ToUInt32($bytes, $eocd) -ne 0x06054b50) { $eocd-- }
    $entries = [BitConverter]::ToUInt16($bytes, $eocd + 10)
    $centralOffset = [BitConverter]::ToUInt32($bytes, $eocd + 16)
    $record = $centralOffset
    for ($i = 1; $i -lt $entries; $i++) {
        $record += 46 + [BitConverter]::ToUInt16($bytes, $record + 28) + [BitConverter]::ToUInt16($bytes, $record + 30) + [BitConverter]::ToUInt16($bytes, $record + 32)
    }
    if ([Text.Encoding]::ASCII.GetString($bytes, $record + 46, [BitConverter]::ToUInt16($bytes, $record + 28)) -ne '.signature.p7s') {
        throw "The last entry of '$Path' is not the package signature."
    }
    $signatureOffset = [BitConverter]::ToUInt32($bytes, $record + 42)
    $end = $bytes[$eocd..($bytes.Length - 1)]
    [BitConverter]::GetBytes([uint16]($entries - 1)).CopyTo($end, 8)
    [BitConverter]::GetBytes([uint16]($entries - 1)).CopyTo($end, 10)
    [BitConverter]::GetBytes([uint32]($record - $centralOffset)).CopyTo($end, 12)
    [BitConverter]::GetBytes([uint32]$signatureOffset).CopyTo($end, 16)
    $stream = [IO.File]::Create($Destination)
    try {
        $stream.Write($bytes, 0, $signatureOffset)
        $stream.Write($bytes, $centralOffset, $record - $centralOffset)
        $stream.Write($end, 0, $end.Length)
    }
    finally { $stream.Dispose() }
}

function Invoke-Scenario {
    param(
        [string] $Name,
        [string] $Directory,
        [string] $Version = $publishedVersion,
        [string] $ExpectedCommitSha = '',
        [string] $ExpectedPackageIds = '',
        [string] $Proxy = '',
        [bool] $ShouldPass,
        [string] $ExpectedText
    )

    $env:GITHUB_OUTPUT = Join-Path $root "$Name.output"
    $env:EXPECTED_COMMIT_SHA = $ExpectedCommitSha
    $env:EXPECTED_PACKAGE_IDS = $ExpectedPackageIds
    $env:HTTPS_PROXY = $Proxy
    $log = (& dotnet run --file $validator -- $Directory $Version 2>&1) -join "`n"
    $passed = $LASTEXITCODE -eq 0
    if ($passed -ne $ShouldPass -or -not $log.Contains($ExpectedText)) {
        throw "Scenario '$Name' expected $(if ($ShouldPass) { 'success' } else { 'failure' }) mentioning '$ExpectedText'.`n$log"
    }
    Write-Host "Passed $Name"
}

Push-Location $root
try {
    $signed = Join-Path $root 'signed.nupkg'
    $lowerId = $publishedId.ToLowerInvariant()
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/$lowerId/$publishedVersion/$lowerId.$publishedVersion.nupkg" -OutFile $signed
    New-Item -ItemType Directory "$fixtures/republish", "$fixtures/partial", "$fixtures/empty", "$fixtures/nested/packages" | Out-Null
    Remove-PackageSignature -Path $signed -Destination "$fixtures/republish/$publishedId.$publishedVersion.nupkg"
    Copy-Item "$fixtures/republish/*.nupkg" "$fixtures/partial"
    New-FixturePackage -Id $fixtureId -Version $publishedVersion -Commit $commit -Directory "$fixtures/partial"
    New-FixturePackage -Id $fixtureId -Version $publishedVersion -Commit $commit -Directory "$fixtures/unpublished"
    New-FixturePackage -Id $fixtureId -Version $publishedVersion -Commit $commit -Directory "$fixtures/nested/packages"
    New-FixturePackage -Id $fixtureId -Version '13.0.1' -Commit $commit -Directory "$fixtures/version"
    New-FixturePackage -Id $publishedId -Version $publishedVersion -Commit $commit -Directory "$fixtures/conflict"
    New-FixturePackage -Id $fixtureId -Version $publishedVersion -Commit $commit -Directory "$fixtures/duplicate"
    Copy-Item "$fixtures/duplicate/$fixtureId.$publishedVersion.nupkg" "$fixtures/duplicate/$($fixtureId.ToUpperInvariant()).$publishedVersion.copy.nupkg"

    Invoke-Scenario -Name 'valid unpublished package' -Directory "$fixtures/unpublished" -ExpectedCommitSha $commit -ExpectedPackageIds $fixtureId -ShouldPass $true -ExpectedText "$fixtureId $publishedVersion`: Unpublished"
    Invoke-Scenario -Name 'unsigned local package matching the repository-signed nuget.org package' -Directory "$fixtures/republish" -ShouldPass $true -ExpectedText "$publishedId $publishedVersion`: Identical"
    Invoke-Scenario -Name 'partial publication' -Directory "$fixtures/partial" -ExpectedPackageIds "$publishedId,$($fixtureId.ToUpperInvariant())" -ShouldPass $true -ExpectedText '1 unpublished and 1 already published'
    Invoke-Scenario -Name 'different content under a published version' -Directory "$fixtures/conflict" -ShouldPass $false -ExpectedText 'with different content'
    Invoke-Scenario -Name 'incorrect package version' -Directory "$fixtures/version" -ShouldPass $false -ExpectedText 'declares version 13.0.1; expected 13.0.0'
    Invoke-Scenario -Name 'incorrect expected commit SHA' -Directory "$fixtures/unpublished" -ExpectedCommitSha ('b' * 40) -ShouldPass $false -ExpectedText "declares repository commit '$commit'"
    Invoke-Scenario -Name 'malformed expected commit SHA' -Directory "$fixtures/unpublished" -ExpectedCommitSha 'main' -ShouldPass $false -ExpectedText 'not a full 40-character Git commit SHA'
    Invoke-Scenario -Name 'missing expected package ID' -Directory "$fixtures/unpublished" -ExpectedPackageIds "$fixtureId,$publishedId" -ShouldPass $false -ExpectedText "Missing expected package IDs: $publishedId"
    Invoke-Scenario -Name 'unexpected package ID' -Directory "$fixtures/partial" -ExpectedPackageIds $publishedId -ShouldPass $false -ExpectedText "Unexpected package IDs: $fixtureId"
    Invoke-Scenario -Name 'duplicate package ID' -Directory "$fixtures/duplicate" -ShouldPass $false -ExpectedText "Package ID $fixtureId appears in more than one archive"
    Invoke-Scenario -Name 'empty package directory' -Directory "$fixtures/empty" -ShouldPass $false -ExpectedText 'No NuGet packages were found'
    Invoke-Scenario -Name 'packages below the package directory' -Directory "$fixtures/nested" -ShouldPass $false -ExpectedText 'No NuGet packages were found'
    Invoke-Scenario -Name 'unreachable nuget.org' -Directory "$fixtures/unpublished" -Proxy 'http://127.0.0.1:9' -ShouldPass $false -ExpectedText '::error::'
}
finally {
    Pop-Location
    Remove-Item Env:EXPECTED_COMMIT_SHA, Env:EXPECTED_PACKAGE_IDS, Env:HTTPS_PROXY -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $root -Recurse -Force
}

# Scenarios throw on failure; the last expected native failure must not become this script's exit code.
exit 0
