param(
    [string]$Image = 'mini-redis:0.1.0',
    [string]$RedisImage = 'redis:8-alpine',
    [switch]$Benchmark
)

$ErrorActionPreference = 'Stop'
$suffix = [Guid]::NewGuid().ToString('N').Substring(0, 10)
$container = "miniredis-$suffix"
$network = "$container-network"
$volume = "$container-data"

function Invoke-Docker {
    $output = & docker @args
    if ($LASTEXITCODE -ne 0) {
        throw "Docker command failed with exit code $LASTEXITCODE"
    }
    return $output
}

function Wait-Healthy {
    for ($i = 0; $i -lt 30; $i++) {
        $status = Invoke-Docker inspect -f '{{.State.Health.Status}}' $container
        if ($status -eq 'healthy') {
            return
        }
        Start-Sleep -Seconds 1
    }
    Invoke-Docker logs $container
    throw 'MiniRedis did not become healthy'
}

function Start-MiniRedis {
    Invoke-Docker run -d --name $container --network $network --health-interval 1s --mount "type=volume,src=$volume,dst=/data" $Image | Out-Null
    Wait-Healthy
}

function Invoke-Redis {
    Invoke-Docker run --rm --network $network $RedisImage redis-cli -2 --raw -h $container @args
}

Invoke-Docker network create $network | Out-Null
try {
    Invoke-Docker volume create $volume | Out-Null
    Start-MiniRedis
    if ((Invoke-Docker exec $container id -u) -eq '0') {
        throw 'MiniRedis is running as root'
    }
    if ((Invoke-Redis PING) -ne 'PONG' -or (Invoke-Redis SET smoke-key first) -ne 'OK') {
        throw 'redis-cli could not use the container'
    }
    if ((Invoke-Redis SAVE) -ne 'OK' -or (Invoke-Redis SET smoke-key after-snapshot) -ne 'OK') {
        throw 'Snapshot or append-only log did not accept its write'
    }

    Invoke-Docker kill --signal KILL $container | Out-Null
    Invoke-Docker rm $container | Out-Null
    Start-MiniRedis
    if ((Invoke-Redis GET smoke-key) -ne 'after-snapshot') {
        throw 'The restarted container did not replay its snapshot and AOF'
    }
    if ($Benchmark) {
        Invoke-Docker run --rm --network $network $RedisImage redis-benchmark -h $container -n 1000 -c 4 -t 'ping,set,get' --csv
    }
    'PASS non-root image, healthy probe, upstream redis-cli, and recovery after a forced stop.'
}
finally {
    $existing = & docker ps -aq --filter "name=^/$container$"
    if ($existing) {
        & docker rm -f $container | Out-Null
    }
    & docker volume rm $volume | Out-Null
    & docker network rm $network | Out-Null
}
