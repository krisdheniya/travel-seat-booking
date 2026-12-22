param(
    [ValidateSet('All', 'Burst', 'Redis', 'Load')]
    [string]$Suite = 'All',
    [int]$ApiPort = 18445,
    [int]$PostgresPort = 55445,
    [int]$RedisPort = 16445
)

$ErrorActionPreference = 'Stop'
$runToken = [guid]::NewGuid().ToString('N').Substring(0, 8)
$project = "seat-perf-$runToken"
$network = "${project}_default"
$results = Join-Path ([System.IO.Path]::GetTempPath()) $project
New-Item -ItemType Directory -Path $results | Out-Null
$envFile = Join-Path $results 'compose.env'
$composeArgs = @('-p', $project, '--env-file', $envFile, '-f', 'compose.yaml', '-f', 'benchmarks/perf.compose.yaml')

function Set-ComposeConfig([string]$RedisConnection) {
    @("API_PORT=$ApiPort", "POSTGRES_PORT=$PostgresPort", "REDIS_PORT=$RedisPort", "BENCH_REDIS=$RedisConnection") |
        Set-Content -LiteralPath $envFile -Encoding ascii
}

function Invoke-Sql([string]$Query, [string[]]$Options = @()) {
    $Query | docker compose @composeArgs exec -T postgres psql -U seat_reservation -d seat_reservation -At -v ON_ERROR_STOP=1 @Options
    if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL verification failed.' }
}

function Invoke-K6([string]$Script, [string]$Name, [hashtable]$Settings) {
    $arguments = @('run', '--rm', '-i', '--network', $network, '-e', 'BASE_URL=http://api:8080')
    foreach ($entry in $Settings.GetEnumerator()) {
        $arguments += @('-e', "$($entry.Key)=$($entry.Value)")
    }
    $arguments += @('grafana/k6:1.5.0', 'run', '--quiet', '--no-color', '--no-usage-report', '--log-output=stdout', '--log-format=raw', '-')
    $log = Join-Path $results "$Name.log"
    $output = @(Get-Content -LiteralPath "benchmarks/$Script" -Raw | docker @arguments)
    $exitCode = $LASTEXITCODE
    $output | Set-Content -LiteralPath $log -Encoding utf8
    $output | Where-Object { $_ -notmatch '^reservation-id ' } | ForEach-Object { Write-Host $_ }
    if ($exitCode -ne 0) { throw "k6 exited with code $exitCode. Output is in $log." }
    return $output
}

function Invoke-Burst([string]$Workload, [int]$Vus, [string]$TripId) {
    $runId = "$Workload-$runToken"
    $output = Invoke-K6 'hold.js' $runId @{
        WORKLOAD = $Workload; VUS = $Vus; TRIP_ID = $TripId; RUN_ID = $runId; BURST_DELAY_MS = 2000
    }
    Invoke-Sql (Get-Content -LiteralPath benchmarks/verify.sql -Raw) @(
        '-v', "trip_id=$TripId", '-v', "run_id=$runId", '-v', 'expected_holds=1'
    )
    if ($Workload -eq 'idempotency') {
        $ids = @($output | ForEach-Object { if ($_ -match '^reservation-id ([0-9a-f-]{36})$') { $Matches[1] } })
        $uniqueIds = @($ids | Sort-Object -Unique)
        $stored = Invoke-Sql ('SELECT "ReservationId" FROM idempotency_records WHERE "Key" = ''k6-{0}-shared'';' -f $runId)
        if ($ids.Count -ne $Vus -or $uniqueIds.Count -ne 1 -or $uniqueIds[0] -ne $stored) {
            throw "Found $($ids.Count) responses and $($uniqueIds.Count) distinct IDs. Expected $Vus responses matching the one stored ID."
        }
        Write-Host "All $Vus HTTP response IDs matched the single persisted reservation."
    }
}

function Invoke-Load([string]$Name, [string]$Workload, [int]$Vus, [string]$Duration = '30s', [int]$Iterations = 10000) {
    $output = Invoke-K6 'load.js' $Name @{
        WORKLOAD = $Workload; RUN_ID = "$Name-$runToken"; VUS = $Vus; DURATION = $Duration; ITERATIONS = $Iterations
    }
    $line = $output | Where-Object { $_ -like 'RESULT *' } | Select-Object -Last 1
    if (-not $line) { throw "k6 returned no summary for $Name." }
    return $line.Substring(7) | ConvertFrom-Json
}

function Get-RedisStats {
    $stats = (docker compose @composeArgs exec -T redis redis-cli INFO stats) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw 'Could not read Redis statistics.' }
    return @{
        hits = [long]([regex]::Match($stats, '(?m)^keyspace_hits:(\d+)').Groups[1].Value)
        misses = [long]([regex]::Match($stats, '(?m)^keyspace_misses:(\d+)').Groups[1].Value)
    }
}

function Invoke-CacheComparison {
    Invoke-Sql 'CREATE EXTENSION IF NOT EXISTS pg_stat_statements;'
    $searchCalls = @'
SELECT COALESCE(sum(calls), 0)::bigint FROM pg_stat_statements
WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
  AND query LIKE '%FROM trips AS t%' AND query LIKE '%ORDER BY%';
'@

    foreach ($mode in @('disabled', 'enabled')) {
        $redisConnection = if ($mode -eq 'enabled') { 'redis:6379' } else { '' }
        Set-ComposeConfig $redisConnection
        docker compose @composeArgs up -d --no-deps --wait api
        if ($LASTEXITCODE -ne 0) { throw "API did not start with Redis $mode." }

        $warm = Invoke-Load "cache-$mode-warm" 'search' 50 -Iterations 200
        if ($warm.requests -ne 200 -or $warm.errors -ne 0) { throw "Search warm-up failed with Redis $mode." }
        $beforeDb = [long](Invoke-Sql $searchCalls)
        $beforeCache = Get-RedisStats
        $result = Invoke-Load "cache-$mode" 'search' 50
        $afterDb = [long](Invoke-Sql $searchCalls)
        $afterCache = Get-RedisStats

        $hits = $afterCache.hits - $beforeCache.hits
        $misses = $afterCache.misses - $beforeCache.misses
        $stats = [ordered]@{ mode = $mode; queries = $afterDb - $beforeDb; hits = $hits; misses = $misses }
        $line = 'CACHE ' + ($stats | ConvertTo-Json -Compress)
        Write-Host $line
        $line | Set-Content -LiteralPath (Join-Path $results "cache-$mode-stats.log") -Encoding utf8
        if ($result.requests -ne 10000 -or $result.errors -ne 0) { throw "The Redis $mode run did not complete 10,000 successful searches." }
        if ($mode -eq 'disabled' -and ($stats.queries -ne 10000 -or ($hits + $misses) -ne 0)) {
            throw 'The no-cache baseline did not issue one PostgreSQL query per request and zero Redis lookups.'
        }
        if ($mode -eq 'enabled' -and (($hits + $misses) -ne 10000 -or $stats.queries -ne $misses)) {
            throw 'The cache run did not account for every request in Redis or match PostgreSQL queries to cache misses.'
        }
    }
}

function Invoke-Mixed([string]$Name, [int]$Vus, [string]$Duration) {
    # This database belongs to the disposable Compose project created by this script.
    Invoke-Sql 'TRUNCATE TABLE idempotency_records, reservations;'
    $warm = Invoke-Load "$Name-warm" 'search' 25 -Iterations 200
    if ($warm.errors -ne 0) { throw 'Trip search warm-up failed.' }
    $result = Invoke-Load $Name 'mixed' $Vus -Duration $Duration
    Invoke-Sql (Get-Content -LiteralPath benchmarks/verify-mixed.sql -Raw) @(
        '-v', "run_id=$($result.runId)", '-v', "expected_holds=$($result.operations.hold.count)",
        '-v', "expected_confirmed=$($result.operations.confirm.count)", '-v', "expected_cancelled=$($result.operations.cancel.count)"
    )
    if ($result.errors -ne 0 -or $result.skipped_followups -ne 0) { throw "$Name returned unexpected responses or skipped follow-ups." }
}

Set-ComposeConfig 'redis:6379'
Write-Host "Benchmark logs are stored in $results."
try {
    docker compose @composeArgs up --build -d --wait
    if ($LASTEXITCODE -ne 0) { throw 'The benchmark Compose stack did not become ready.' }

    if ($Suite -in @('All', 'Burst')) {
        Invoke-Burst 'contention' 500 '10000000-0000-4000-8000-000000000001'
        Invoke-Burst 'idempotency' 100 '10000000-0000-4000-8000-000000000002'
    }
    if ($Suite -in @('All', 'Redis')) { Invoke-CacheComparison }
    if ($Suite -in @('All', 'Load')) {
        Invoke-Sql (Get-Content -LiteralPath benchmarks/mixed-data.sql -Raw)
        Invoke-Mixed 'write-warmup' 10 '2s'
        Invoke-Mixed 'sustained' 50 '60s'
        foreach ($count in @(10, 25, 50, 100, 200)) { Invoke-Mixed "scale-$count" $count '30s' }
        Invoke-Mixed 'mixed' 50 '30s'
    }
} finally {
    docker compose @composeArgs down -v
}
