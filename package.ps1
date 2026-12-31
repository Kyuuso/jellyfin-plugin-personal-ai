#Requires -Version 7.5
param([Parameter(Mandatory)][string]$Changelog)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $metadata = Get-Content -LiteralPath 'meta.json' -Raw | ConvertFrom-Json
    $version = $metadata.version
    $repo = 'Kyuuso/jellyfin-plugin-personal-ai'
    $filename = "personal-ai_$version.zip"
    $history = @()
    if (Test-Path -LiteralPath 'manifest.json') {
        $catalog = Get-Content -LiteralPath 'manifest.json' -Raw | ConvertFrom-Json -NoEnumerate -DateKind String
        if ($catalog.Count -ne 1 -or $catalog[0].guid -ne $metadata.guid) { throw 'Unexpected plugin ID' }
        # Jellyfin removes the previous version by its name. With another one it keeps both and installs again on every start.
        if ($catalog[0].name -cne $metadata.name -or
            -not (Select-String -LiteralPath 'src/Plugin.cs' -SimpleMatch "string Name => `"$($metadata.name)`";" -CaseSensitive -Quiet)) {
            throw 'The name of a published plugin cannot change, neither in meta.json nor in Plugin.cs'
        }
        $history = @($catalog[0].versions)
        if ($history | Where-Object { [version]$_.version -ge [version]$version }) {
            throw 'Increase the version before preparing a new release.'
        }
    }

    dotnet build src/Jellyfin.Plugin.PersonalAI.csproj -c Release -v q /clp:ErrorsOnly -p:UseSharedCompilation=false
    if ($LASTEXITCODE) { throw 'Plugin build failed' }
    dotnet build tests/Tests.csproj -v q /clp:ErrorsOnly -p:UseSharedCompilation=false
    if ($LASTEXITCODE) { throw 'Test build failed' }
    dotnet tests/bin/Debug/net10.0/Tests.dll
    if ($LASTEXITCODE) { throw 'Tests failed' }
    dotnet build tests/Engine/Engine.csproj -v q /clp:ErrorsOnly -p:UseSharedCompilation=false
    if ($LASTEXITCODE) { throw 'Engine test build failed' }
    dotnet tests/Engine/bin/Debug/net10.0/Engine.dll
    if ($LASTEXITCODE) { throw 'Engine tests failed' }
    node --check src/Web/profile.js
    if ($LASTEXITCODE) { throw 'Invalid JavaScript' }
    node --check src/Web/setup.js
    if ($LASTEXITCODE) { throw 'Invalid JavaScript' }
    node --check src/Web/wrapped.js
    if ($LASTEXITCODE) { throw 'Invalid JavaScript' }
    node --check src/Web/shared.js
    if ($LASTEXITCODE) { throw 'Invalid JavaScript' }

    $dll = Get-Item -LiteralPath "src/bin/Release/net10.0/$($metadata.assemblies[0])"
    if ([Reflection.AssemblyName]::GetAssemblyName($dll.FullName).Version.ToString() -ne $version) {
        throw 'Assembly and package versions differ'
    }
    New-Item -ItemType Directory -Force -Path 'dist' | Out-Null
    $zip = Join-Path 'dist' $filename
    $files = @($metadata.assemblies | ForEach-Object { (Get-Item -LiteralPath "src/bin/Release/net10.0/$_").FullName }) + (Get-Item -LiteralPath 'THIRD-PARTY-LICENSES.txt').FullName
    Compress-Archive -LiteralPath $files -DestinationPath $zip -Force
    # Jellyfin 12.4 requires MD5 for the catalog. Also publish a SHA-256 digest.
    $md5 = (Get-FileHash -LiteralPath $zip -Algorithm MD5).Hash.ToLowerInvariant()
    $sha = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    # With the line ending of Windows, sha256sum -c does not find the file.
    "$sha  $filename`n" | Set-Content -LiteralPath "$zip.sha256" -Encoding utf8NoBOM -NoNewline
    $release = [ordered]@{
        version = $version
        changelog = $Changelog
        targetAbi = $metadata.targetAbi
        sourceUrl = "https://github.com/$repo/releases/download/v$version/$filename"
        checksum = $md5
        timestamp = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
    }
    $entry = [ordered]@{
        guid = $metadata.guid
        name = $metadata.name
        description = $metadata.description
        overview = $metadata.overview
        owner = 'Kyuuso'
        category = $metadata.category
        versions = @($release) + $history
    }
    ConvertTo-Json -InputObject @($entry) -Depth 8 | Set-Content -LiteralPath 'manifest.json' -Encoding utf8NoBOM
    Write-Output "Ready for v$version - $zip and $zip.sha256"
} finally {
    Pop-Location
}
