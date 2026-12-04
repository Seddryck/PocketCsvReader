$ErrorActionPreference = 'Stop'
$scratch = [System.IO.Directory]::CreateTempSubdirectory('PocketCsvDataFusion-')
$east = Join-Path $scratch.FullName 'region=east'
$west = Join-Path $scratch.FullName 'region=west'
$eastCsv = Join-Path $east 'orders.csv'
$westCsv = Join-Path $west 'orders.csv'
$eastIndex = "$eastCsv.bitmap.idx"
$westIndex = "$westCsv.bitmap.idx"
$query = Join-Path $scratch.FullName 'lookup.sql'
$project = Join-Path $PSScriptRoot 'PocketCsvDataFusion.csproj'
$tableArgs = @('--hive-table', 'sales', 'id:int64,status:string,amount:int64', 'lf',
    $scratch.FullName, 'region', '--bitmap', 'id,status')
$plainArgs = @('--table', 'sales', 'id:int64,status:string,amount:int64', 'lf', $westCsv, '--bitmap', 'id,status')

try {
    [void][System.IO.Directory]::CreateDirectory($east)
    [void][System.IO.Directory]::CreateDirectory($west)
    [System.IO.File]::WriteAllText($eastCsv, "id,status,amount`n2,open,100`n")
    [System.IO.File]::WriteAllText($westCsv, "amount,status,id`n10,open,2`n20,closed,2`n30,open,3`n")
    [System.IO.File]::WriteAllText($query,
        "SELECT SUM(amount) FROM sales WHERE region = 'west' AND id = 2 AND status = 'open' AND amount < 15")

    dotnet run --project $project -c Release -- --build-indexes @tableArgs
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $eastIndex) -or !(Test-Path -LiteralPath $westIndex)) {
        throw 'Expected the build command to publish both bitmap sidecars.'
    }

    [System.IO.File]::WriteAllText($eastIndex, 'invalid sidecar')
    $output = dotnet run --no-build --project $project -c Release -- $query @tableArgs
    if ($LASTEXITCODE -ne 0 -or ($output -join "`n") -notmatch '(?m)^\|\s+10\s+\|$') {
        throw "Expected one matching indexed row in the west partition.`n$($output -join "`n")"
    }

    [System.IO.File]::WriteAllText($query, 'SELECT COUNT(*) FROM sales WHERE id = 99')
    $output = dotnet run --no-build --project $project -c Release -- $query @plainArgs
    if ($LASTEXITCODE -ne 0 -or ($output -join "`n") -notmatch '(?m)^\|\s+0\s+\|$') {
        throw "Expected an indexed lookup with no matches to return zero rows.`n$($output -join "`n")"
    }

    [System.IO.File]::WriteAllText($query,
        "SELECT SUM(amount) FROM sales WHERE id = 2 AND status = 'open' AND amount < 15")
    [System.IO.File]::WriteAllText($westIndex, 'invalid sidecar')
    $output = dotnet run --no-build --project $project -c Release -- $query @plainArgs 2>&1
    if ($LASTEXITCODE -eq 0 -or ($output -join "`n") -notmatch '(?i)bitmap|sidecar') {
        throw "Expected the query to reject a corrupt sidecar in the selected partition.`n$($output -join "`n")"
    }

    Remove-Item -LiteralPath $westIndex
    $output = dotnet run --no-build --project $project -c Release -- $query @plainArgs
    if ($LASTEXITCODE -ne 0 -or ($output -join "`n") -notmatch '(?m)^\|\s+10\s+\|$' -or (Test-Path -LiteralPath $westIndex)) {
        throw "Expected a sequential fallback that leaves the missing sidecar untouched.`n$($output -join "`n")"
    }

    Write-Output 'Bitmap index pushdown checks passed.'
}
finally {
    foreach ($path in @($query, $eastIndex, $westIndex, $eastCsv, $westCsv, $east, $west, $scratch.FullName)) {
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path
        }
    }
}
