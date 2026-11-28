param([Parameter(Mandatory)][string] $OutputPath)

$ErrorActionPreference = 'Stop'
$metadataJson = cargo metadata --format-version 1 --locked --filter-platform x86_64-pc-windows-msvc
if ($LASTEXITCODE -ne 0) {
    throw 'Could not read the locked Rust dependency metadata.'
}

$metadata = $metadataJson | ConvertFrom-Json
$dependencies = $metadata.packages |
    Where-Object { $_.source -and $_.id -in $metadata.resolve.nodes.id } |
    Sort-Object -Property name, version

$notices = foreach ($dependency in $dependencies) {
    $directory = Split-Path $dependency.manifest_path -Parent
    "$($dependency.name) $($dependency.version) ($($dependency.license))"
    $licenseFiles = Get-ChildItem -LiteralPath $directory -File -Recurse -Depth 3 |
        Where-Object Name -Match '^(LICENSE|LICENCE|NOTICE|COPYING|COPYRIGHT)([.\-_].*)?$' |
        Sort-Object -Property FullName
    foreach ($file in $licenseFiles) {
        [IO.Path]::GetRelativePath($directory, $file.FullName)
        Get-Content -LiteralPath $file.FullName -Raw
    }
    ''
}

$notices | Set-Content -LiteralPath $OutputPath -Encoding utf8
