# Build a Windows x64 native executable and package only the files used at runtime.
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Build on Windows x64.' }
$previousOs = $env:OS
try {
    # Some GUI launchers omit OS from their inherited environment.
    if (-not $env:OS) { $env:OS = 'Windows_NT' }
    $output = Join-Path $PSScriptRoot 'artifacts\win-x64'
    $project = Join-Path $PSScriptRoot 'Wnginx.csproj'
    dotnet publish $project -c Release -r win-x64 -o $output
    if ($LASTEXITCODE -ne 0) { throw 'Native publish failed.' }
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
$archivePath = Join-Path $PSScriptRoot 'artifacts\Wnginx-win-x64.zip'
$entries = [ordered]@{
    'Wnginx.exe' = Join-Path $output 'Wnginx.exe'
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
$stream = [System.IO.File]::Create($archivePath)
try {
    $zip = [System.IO.Compression.ZipArchive]::new($stream, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($item in $entries.GetEnumerator()) {
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $item.Value, $item.Key)
        }
    } finally { $zip.Dispose() }
} finally { $stream.Dispose() }
Get-Item -LiteralPath $archivePath | Select-Object FullName, Length
