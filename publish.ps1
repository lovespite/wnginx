# Build both native executables. A version override lets tests build the next release separately.
param(
    [ValidatePattern('^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$')]
    [string]$Version,
    [string]$ArchivePath
)
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Build on Windows x64.' }
if (-not $ArchivePath) {
    $name = if ($Version) { "Wnginx-$Version-win-x64.zip" } else { 'Wnginx-win-x64.zip' }
    $ArchivePath = Join-Path $PSScriptRoot "artifacts\$name"
}
$ArchivePath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ArchivePath)
$previousOs = $env:OS
try {
    # Some GUI launchers omit OS from their inherited environment.
    if (-not $env:OS) { $env:OS = 'Windows_NT' }
    $output = Join-Path $PSScriptRoot 'artifacts\win-x64'
    $project = Join-Path $PSScriptRoot 'Wnginx.csproj'
    $properties = @()
    if ($Version) {
        $output += "-$Version"
        $properties += "-p:Version=$Version"
    }
    dotnet publish $project -c Release -r win-x64 -o $output @properties
    if ($LASTEXITCODE -ne 0) { throw 'Native publish failed.' }
    # The installed updater has its own version and does not replace itself during an update.
    dotnet publish (Join-Path $PSScriptRoot 'Updater\Wnginx.Updater.csproj') -c Release -r win-x64 -o $output
    if ($LASTEXITCODE -ne 0) { throw 'Updater publish failed.' }
    # Package only the project's UI files, never unrelated files left in a previous publish.
    $manifest = dotnet msbuild $project -property:Configuration=Release -getItem:WebAsset
    if ($LASTEXITCODE -ne 0) { throw 'Could not list front-end files.' }
    $webFiles = ($manifest | Out-String | ConvertFrom-Json).Items.WebAsset
    if (-not $webFiles) { throw 'Missing front-end files.' }
} finally {
    $env:OS = $previousOs
}

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$assets = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'obj\project.assets.json') -Raw | ConvertFrom-Json
$roots = $assets.packageFolders.PSObject.Properties.Name
$entries = [ordered]@{
    'Wnginx.exe' = Join-Path $output 'Wnginx.exe'
    'Wnginx.Updater.exe' = Join-Path $output 'Wnginx.Updater.exe'
    'README.md' = Join-Path $PSScriptRoot 'README.md'
    'examples/site.cjs' = Join-Path $PSScriptRoot 'examples\site.cjs'
    'examples/wnginx.deploy.xml' = Join-Path $PSScriptRoot 'examples\wnginx.deploy.xml'
    'schemas/v1/wnginx.deploy.xsd' = Join-Path $PSScriptRoot 'schemas\v1\wnginx.deploy.xsd'
}
foreach ($file in $webFiles) {
    $entries[$file.Identity.Replace('\', '/')] = Join-Path $output $file.Identity
}
foreach ($package in @('Microsoft.NETCore.App.Runtime.win-x64','Microsoft.AspNetCore.App.Runtime.win-x64','System.IO.Hashing','System.DirectoryServices.Protocols')) {
    $id = ($assets.libraries.PSObject.Properties.Name | Where-Object { $_ -like "$package/*" } | Select-Object -First 1)
    if (-not $id) {
        $runtime = $assets.project.frameworks.PSObject.Properties.Value.downloadDependencies |
            Where-Object { $_.name -eq $package } | Select-Object -First 1
        if ($runtime.version -notmatch '(\d+\.\d+\.\d+)') { throw "No runtime version found for $package" }
        $id = "$package/$($Matches[1])"
    }
    $folder = $roots | ForEach-Object { Join-Path $_ $id } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    foreach ($file in @('LICENSE.txt','THIRD-PARTY-NOTICES.txt')) {
        # The LDAP package ships notices and declares the same .NET MIT license in its nuspec.
        $entries["notices/$package/$file"] = if ($package -eq 'System.DirectoryServices.Protocols' -and $file -eq 'LICENSE.txt') {
            $entries['notices/Microsoft.NETCore.App.Runtime.win-x64/LICENSE.txt']
        } else { Join-Path $folder $file }
    }
}
# YARP 2.3.0 uses the .NET Foundation MIT license.
$entries['notices/Yarp.ReverseProxy/LICENSE.txt'] = $entries['notices/Microsoft.NETCore.App.Runtime.win-x64/LICENSE.txt']
$info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($entries['Wnginx.exe'])
$release = "$($info.FileMajorPart).$($info.FileMinorPart).$($info.FileBuildPart)"
if ($Version -and $Version -ne $release) { throw "Expected Wnginx $Version, found $release." }
# The manifest checks completeness and integrity. It is not a publisher signature.
$hashes = [ordered]@{}
foreach ($item in $entries.GetEnumerator()) {
    $hashes[$item.Key] = (Get-FileHash -LiteralPath $item.Value -Algorithm SHA256).Hash.ToLowerInvariant()
}
$update = [ordered]@{
    product = 'Wnginx'
    version = $release
    platform = 'win-x64'
    protocol = 1
    files = $hashes
}
$entries['wnginx.update.json'] = Join-Path $output 'wnginx.update.json'
[System.IO.File]::WriteAllText($entries['wnginx.update.json'], ($update | ConvertTo-Json -Depth 4), [System.Text.UTF8Encoding]::new($false))
[void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($ArchivePath))
$stream = [System.IO.File]::Create($ArchivePath)
try {
    $zip = [System.IO.Compression.ZipArchive]::new($stream, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($item in $entries.GetEnumerator()) {
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $item.Value, $item.Key)
        }
    } finally { $zip.Dispose() }
} finally { $stream.Dispose() }
Get-Item -LiteralPath $ArchivePath | Select-Object FullName, Length
