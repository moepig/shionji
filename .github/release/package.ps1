$ErrorActionPreference = 'Stop'
$version = $env:VERSION.Substring(1)
dotnet publish src/Shionji.App.WinUI/Shionji.App.WinUI.csproj -c Release -r win-x64 "-p:Version=$version" -o publish
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$actual = (Get-Item publish/Shionji.exe).VersionInfo.ProductVersion.Split('+')[0]
if ($actual -cne $version) { throw "Expected $version, built $actual" }

Add-Type -AssemblyName System.IO.Compression.FileSystem
$dir = New-Item -ItemType Directory -Path distribution
$name = "shionji-$version-win-x64.zip"
$path = Join-Path $dir.FullName $name
[IO.Compression.ZipFile]::CreateFromDirectory((Resolve-Path publish).Path, $path)
$zip = [IO.Compression.ZipFile]::OpenRead($path)
try {
    foreach ($file in 'Shionji.exe', 'Shionji.dll', 'Shionji.pri', 'Microsoft.UI.Xaml.dll') {
        if (-not ($zip.Entries | Where-Object { $_.FullName -eq $file -and $_.Length -gt 0 })) { throw "Missing $file in $name" }
    }
} finally {
    $zip.Dispose()
}
$hash = (Get-FileHash $path -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path distribution/checksums.txt -Value "$hash  $name" -Encoding ascii
