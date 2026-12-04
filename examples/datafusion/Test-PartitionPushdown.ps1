$ErrorActionPreference = 'Stop'
$scratch = [System.IO.Directory]::CreateTempSubdirectory('PocketCsvDataFusion-')
$east = Join-Path $scratch.FullName 'region=east'
$west = Join-Path $scratch.FullName 'region=west'
$excluded = Join-Path $east 'orders.csv'
$selected = Join-Path $west 'orders.csv'
$query = Join-Path $scratch.FullName 'count.sql'
$plain = Join-Path $scratch.FullName 'orders.csv'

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

    [System.IO.File]::WriteAllText($plain, "customer_id,amount`n1,10`n2,invalid_amount`n3,30`n")
    [System.IO.File]::WriteAllText($query,
        'SELECT COUNT(*) AS matched, SUM(amount) AS total FROM sales WHERE customer_id <> 2')
    $output = dotnet run --no-build --project $project -c Release -- $query --table sales 'customer_id:int64,amount:int64' lf $plain
    if ($LASTEXITCODE -ne 0 -or ($output -join "`n") -notmatch '(?m)^\|\s+2\s+\|\s+40\s+\|$') {
        throw "Expected the row with an invalid amount to be rejected before Arrow conversion.`n$($output -join "`n")"
    }

    [System.IO.File]::WriteAllText($query, 'SELECT COUNT(*) AS matched FROM sales WHERE customer_id = 7')
    $output = dotnet run --no-build --project $project -c Release -- $query --table sales 'customer_id:int64,amount:int64' lf $plain
    if ($LASTEXITCODE -ne 0 -or ($output -join "`n") -notmatch '(?m)^\|\s+0\s+\|$') {
        throw "Expected the count-only scan to return zero matches.`n$($output -join "`n")"
    }

    Write-Output 'Partition and row pushdown checks passed.'
}
finally {
    foreach ($path in @($query, $plain, $excluded, $selected, $east, $west, $scratch.FullName)) {
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path
        }
    }
}
