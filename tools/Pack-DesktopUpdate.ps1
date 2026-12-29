param([string]$Desktop = (Join-Path $PSScriptRoot '..\publish\win-x86'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$source = (Resolve-Path -LiteralPath $Desktop).Path
foreach ($name in 'CanStudio.exe','CanStudio.dll','CanStudio.runtimeconfig.json','CanStudio.deps.json',
    'coreclr.dll','hostfxr.dll','driver-host\CanStudio.DriverHost.exe','driver-host\CanStudio.DriverHost.dll','driver-host\Ginkgo_Driver.dll') {
    if (![IO.File]::Exists((Join-Path $source $name))) { throw "Missing $name in $source" }
}
$version = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $source 'CanStudio.dll')).Version.ToString(3)
$root = Split-Path $PSScriptRoot -Parent
$expected = ([xml](Get-Content (Join-Path $root 'src\CanStudio.App\CanStudio.App.csproj') -Raw)).Project.PropertyGroup.Version
if ($version -ne $expected) { throw "Desktop $version does not match project $expected" }
$out = Join-Path $root "dist\v$version"
New-Item -ItemType Directory -Force -Path $out | Out-Null
$zip = Join-Path $out 'CANStudio-desktop-win-x86.zip'
if (Test-Path -LiteralPath $zip) { throw "Package already exists: $zip" }
# Only package clean runtime binaries, never user data, credentials, logs or local settings.
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in Get-ChildItem -LiteralPath $source -File -Recurse) {
        if ($file.Name -notmatch '\.(dll|exe|runtimeconfig\.json|deps\.json)$') { continue }
        $entry = $file.FullName.Substring($source.Length + 1).Replace('\','/')
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $entry, [IO.Compression.CompressionLevel]::Fastest) | Out-Null
    }
} finally { $archive.Dispose() }
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  CANStudio-desktop-win-x86.zip" | Set-Content (Join-Path $out 'SHA256SUMS.txt') -Encoding ASCII
Write-Output "GitHub Release v$version : $zip"
