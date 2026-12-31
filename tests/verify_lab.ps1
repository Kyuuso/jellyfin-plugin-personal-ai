# Run from the repository root, against a fresh lab from lab_setup.py and lab_load.py.
$ErrorActionPreference = 'Stop'
$compose = '.work/cluster/compose.json'
$project = 'jpsync-local-check'
if ((Get-Content -LiteralPath $compose -Raw | ConvertFrom-Json).name -ne $project) { throw 'Unexpected Compose project' }
$containers = docker compose -f $compose ps --format '{{.Name}}'
if ($containers.Count -ne 9 -or ($containers | Where-Object { $_ -notmatch '^jpsync-local-check-((gw|jf)-[abcd]|tester)-1$' })) {
    throw 'Expected four test sites, their gateways and one tester'
}
foreach ($net in @('a','b','c','d','control','controlc','wan')) {
    if ((docker network inspect --format '{{.Internal}}' "${project}_$net") -ne 'true') { throw "Non-isolated network: $net" }
}
function Invoke-LabPhase([string]$Phase) {
    docker compose -f $compose exec -T tester python -I tests/lab_services.py $Phase
    if ($LASTEXITCODE -eq 0) { return }
    # The test only sees an HTTP status. These say what the gateways and the servers saw.
    docker compose -f $compose logs --no-color --timestamps --since 2m gw-a gw-b gw-c gw-d jf-a jf-b jf-c 2>&1 |
        Select-String '\[error\]|\[ERR\]|\[FTL\]|Personal Sync' | Select-Object -Last 30 | Out-Host
    throw "Failed phase $Phase"
}
function Restart-LabB {
    docker compose -f $compose restart jf-b
    if ($LASTEXITCODE -ne 0) { throw 'Could not restart lab Jellyfin B' }
    Invoke-LabPhase wait
}
function Invoke-OfflinePhase([ValidateSet('b','c')] [string]$Site, [string]$Phase, [switch]$Restart) {
    $gateway = "$project-gw-$Site-1"
    docker network disconnect "${project}_wan" $gateway
    if ($LASTEXITCODE -ne 0) { throw "Could not disconnect $gateway" }
    try {
        Invoke-LabPhase $Phase
        if ($Restart) { Restart-LabB }
    } finally {
        docker network connect --alias "gw-$Site" "${project}_wan" $gateway
        if ($LASTEXITCODE -ne 0) { throw "Could not reconnect $gateway" }
        Start-Sleep -Seconds 2
    }
}
function Edit-LabA([ValidateSet('break','restore')] [string]$Step) {
    docker compose -f $compose stop jf-a
    if ($LASTEXITCODE -ne 0) { throw 'Could not stop lab Jellyfin A' }
    try {
        python -I tests/lab_damage.py $Step
        if ($LASTEXITCODE -ne 0) { throw "Could not $Step the lab account" }
    } finally {
        docker compose -f $compose start jf-a
        if ($LASTEXITCODE -ne 0) { throw 'Could not restart lab Jellyfin A' }
    }
}
function Invoke-StalledPhase([string]$Phase, [ValidateSet('b','c')] [string]$Site = 'c') {
    docker compose -f $compose pause "jf-$Site"
    if ($LASTEXITCODE -ne 0) { throw "Could not pause lab Jellyfin $Site" }
    try { Invoke-LabPhase $Phase }
    finally {
        docker compose -f $compose unpause "jf-$Site"
        if ($LASTEXITCODE -ne 0) { throw "Could not resume lab Jellyfin $Site" }
    }
}
Invoke-LabPhase setup
Invoke-LabPhase seerr
Invoke-LabPhase run
Invoke-LabPhase prepare
Invoke-LabPhase availability
Invoke-LabPhase services
docker compose -f $compose stop jf-c
if ($LASTEXITCODE -ne 0) { throw 'Could not stop lab Jellyfin C' }
try {
    python -I tests/lab_skew.py
    if ($LASTEXITCODE -ne 0) { throw 'Could not date the lab event' }
} finally {
    docker compose -f $compose start jf-c
    if ($LASTEXITCODE -ne 0) { throw 'Could not restart lab Jellyfin C' }
}
Invoke-LabPhase services_skew
Invoke-LabPhase plain
Invoke-LabPhase activation
Restart-LabB
Invoke-LabPhase recover
Invoke-LabPhase stalled_prepare
Invoke-StalledPhase stalled
Invoke-StalledPhase stalled_choice b
Invoke-StalledPhase stalled_conflict
Invoke-LabPhase prepare
Invoke-StalledPhase slow_c
Invoke-OfflinePhase b offline -Restart
Invoke-LabPhase catchup
Invoke-LabPhase automatic
Invoke-OfflinePhase b revoke
Invoke-LabPhase check_revoked
Invoke-LabPhase clear_prepare
Invoke-OfflinePhase b clear_offline -Restart
Invoke-LabPhase clear_back
Invoke-LabPhase versions
Invoke-LabPhase backup
python -I tests/lab_damage.py save
if ($LASTEXITCODE -ne 0) { throw 'Could not save the lab account' }
Invoke-LabPhase advance
Edit-LabA break
Invoke-LabPhase damaged
Edit-LabA restore
Invoke-LabPhase restored
Invoke-LabPhase load
Invoke-LabPhase anime
Invoke-LabPhase prepare
Invoke-OfflinePhase c c_offline -Restart
Invoke-LabPhase c_back
Invoke-LabPhase later
Invoke-LabPhase provider_order
Invoke-LabPhase shared
Invoke-LabPhase handover
Invoke-LabPhase match
Invoke-LabPhase waiting
Invoke-OfflinePhase b waited
Invoke-LabPhase replaced
Invoke-LabPhase deleted
Invoke-LabPhase relinked
Invoke-LabPhase lists
# Jellyfin writes some environment variables to its log. None of them can be a secret.
$services = (Get-Content -LiteralPath $compose -Raw | ConvertFrom-Json).services
foreach ($site in @('a','b','c')) {
    $log = (docker compose -f $compose logs --no-color "jf-$site") -join "`n"
    if ($LASTEXITCODE -ne 0 -or $log -notmatch 'Environment Variables') { throw "Could not read the startup log of $site" }
    foreach ($name in @('PERSONAL_SYNC_KEY','PERSONAL_SEERR_KEY')) {
        $value = $services."jf-$site".environment.$name
        if (($value -and $log.Contains($value)) -or $log.Contains($name)) { throw "The log of $site contains $name" }
    }
}
$requests = docker compose -f $compose logs --no-color gw-a gw-b gw-c | Select-String '/AI/Sync/Peer/\w+ 200 '
if ($LASTEXITCODE -ne 0 -or !$requests -or ($requests | Where-Object { $_.Line -notmatch 'TLSv1.3 .* legacy:0 payload:WRAPPED' })) {
    throw 'Expected protected peer messages over TLS 1.3'
}
Write-Output "PASS $($requests.Count) protected peer requests, four Jellyfin sites, seven isolated networks"
