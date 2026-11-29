$ErrorActionPreference = 'Stop'
$scratch = [System.IO.Directory]::CreateTempSubdirectory('PocketCsvDataFusion-')
$east = Join-Path $scratch.FullName 'region=east'
$west = Join-Path $scratch.FullName 'region=west'
$excluded = Join-Path $east 'orders.csv'
$selected = Join-Path $west 'orders.csv'
$query = Join-Path $scratch.FullName 'count.sql'

try {
    [void][System.IO.Directory]::CreateDirectory($east)
    [void][System.IO.Directory]::CreateDirectory($west)
    [System.IO.File]::WriteAllText($excluded, "unexpected_header`n1`n")
    [System.IO.File]::WriteAllText($selected, "customer_id`n1`n2`n3`n")
    [System.IO.File]::WriteAllText($query,
        "SELECT COUNT(*) AS matched FROM sales WHERE region = 'west' AND customer_id <> 2")

    $project = Join-Path $PSScriptRoot 'PocketCsvDataFusion.csproj'
    $output = dotnet run --project $project -c Release -- $query --hive-table sales 'customer_id:int64' lf $scratch.FullName region
    if ($LASTEXITCODE -ne 0 -or ($output -join "`n") -notmatch '(?m)^\|\s+2\s+\|$') {
        throw "Expected two matching rows with the malformed east partition excluded.`n$($output -join "`n")"
    }

    Write-Output 'Partition pushdown check passed.'
}
finally {
    foreach ($path in @($query, $excluded, $selected, $east, $west, $scratch.FullName)) {
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path
        }
    }
}
