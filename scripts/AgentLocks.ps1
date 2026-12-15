#!/usr/bin/env pwsh
# AgentLocks.ps1
# Reusable Redis work-item locks for the issue-pr-loop skill (concurrent agents).
#
# Release removes its recorded clean worktree before dropping the Redis lock.
# Local branches and detached commits survive for later checkout. Dirty or Git-locked
# worktrees remain on disk with an explicit diagnostic.
#
# The default local mode uses this machine's Docker Redis and coordinates only workers
# on this machine. Workers on several machines must all opt into shared mode with the
# same endpoint. See scripts/AgentLocks.md for deployment, credentials and migration.
# The lock AUTO-EXPIRES after TTL (see $lockTtlSeconds,
# 2h). Agents do NOT heartbeat it periodically — they just `release` when done, or let
# it expire if they die. The cross-process claim that outlives the lock is GitHub's
# in-progress label / open PR, so a lock expiring under a slow-but-live agent is
# backstopped there; `renew` exists only for the rare unit that runs past the TTL.
#
# The acquiring agent's token is cached under a stable owner-identity namespace, then
# keyed by lock name, so renew/release do NOT need the token passed back. Owner identity
# resolves from -OwnerId, MODULARPIPELINES_AGENT_LOCK_OWNER_ID, CODEX_THREAD_ID, or CLAUDE_CODE_SESSION_ID (in that order).
# Callers outside Codex and Claude Code must provide an explicit owner. There is deliberately
# no machine-wide fallback. Redis remains the sole ownership authority (token-checked
# EVAL on release/renew); the state file is only the agent's private token cache, never
# an ownership signal. A losing acquire prints HELD and writes nothing.
#
# Verbs:
#   acquire  -LockName pr-1234 [-Worktree <path>]
#              stdout = token, exit 0    -> acquired (auto-expires after TTL)
#              stderr = "HELD", exit 3   -> already locked by someone; skip
#   release  [-LockName pr-1234]
#              exit 0                    -> released; reports checkout removal/preservation
#              stderr = "STALE", exit 5  -> token mismatch/expired; do NOT delete or
#                                           overwrite; just skip
#   renew    -LockName pr-1234 [-Worktree <path>]   (OPTIONAL — NOT periodic)
#              exit 0 (silent)           -> TTL re-armed. Call only for a unit that may
#                                           run past the TTL, or once with -Worktree to
#                                           write the auto-derive marker. A FREE lock is
#                                           taken back with the cached token.
#              stderr = "LOST", exit 4   -> another owner holds it; abandon the item
#   status   [-LockName pr-1234]
#              stdout = HELD-BY-ME | HELD | FREE, exit 0
#              read-only; unavailable Redis returns exit 1 without starting infrastructure
#   ping                                  (no lock name or owner needed)
#              exit 0                    -> lock Redis answers; exit 1 -> it does not
#   defer    -LockName pr-1234 -Fingerprint <text> [-DeferSeconds n]
#              exit 0                    -> records that the item was deferred while its
#                                           GitHub state matched <text>; expires after n s
#   undefer  -LockName pr-1234            -> drops the item's deferral record; exit 0
#   held -LockName pr-1234[,issue-56,...] -> occupied names only
#   deferred -LockName pr-1234[,issue-56,...]
#              stdout = one `<lock name>=<fingerprint>` line per recorded deferral; exit 0
#   Deferral records are advisory. Start-IssuePrLoop.ps1 skips an item while its current
#   fingerprint equals the recorded one, so an unchanged blocker is not re-examined.
#
# Common failure exit: 1 (docker/redis unavailable, or no cached token for
# renew/release). 2 = bad usage / lock name or owner identity could not be resolved.
#
# Lock-name resolution (renew/release/status): -LockName is OPTIONAL there. When
# omitted it is resolved from, in order: (1) a marker persisted in the current
# worktree's per-worktree git config (`agent.lockName`), which
# `acquire`/`renew -Worktree` writes after enabling `extensions.worktreeConfig`,
# together with the worktree path it belongs to (`agent.lockWorktree`). A marker
# whose path names another checkout was copied by `git worktree add` and is ignored.
# The main checkout never receives a marker. Then (2) an `issue-<N>-*` branch name
# -> `issue-<N>`. `acquire` still REQUIRES an explicit name (or an `issue-<N>-*`
# branch): it runs before the worktree exists, and a PR lock's number (`pr-<N>`) is not derivable from the branch (`issue-<M>-...`).
# For PR locks either pass -LockName to release, or write the marker once via
# `renew -Worktree` (or `acquire -Worktree` if the worktree already exists).
#
# Usage:
#   $token = pwsh scripts/AgentLocks.ps1 acquire -LockName pr-1234
#   if ($LASTEXITCODE -ne 0) { <skip this item> }
#   ... do the unit of work — NO periodic refresh ...
#   pwsh scripts/AgentLocks.ps1 release -LockName pr-1234
#   # optional, only if the unit may exceed the TTL:
#   pwsh scripts/AgentLocks.ps1 renew -LockName pr-1234
#   # outside Codex, set one stable value for every command from the same agent:
#   $env:MODULARPIPELINES_AGENT_LOCK_OWNER_ID = 'my-agent-run-id'

[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidateSet('acquire', 'release', 'renew', 'status', 'ping', 'defer', 'undefer', 'deferred', 'held')]
    [string]$Verb,

    [string]$LockName = '',
    [string]$Worktree = '',
    [string]$OwnerId = '',
    [string]$Fingerprint = '',
    # Retain a 90-day triage audit for one extra day to preserve its backoff count.
    [ValidateRange(60, 7862400)]
    [int]$DeferSeconds = 21600
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'WorktreeCleanup.ps1')

# Store absolute paths so release works from any checkout of this repository.
if ($Worktree) { $Worktree = [IO.Path]::GetFullPath($Worktree) }

$redisContainer = 'modularpipelines-agent-locks-redis'
$lockTtlSeconds = 7200 # 2 hours: the dead-man's switch. Longer than nearly every
# unit of work; a dead agent frees the item within this window. No periodic
# heartbeat — use `renew` only for the rare unit that runs past it.
$stateRoot = Join-Path ([System.IO.Path]::GetTempPath()) 'modularpipelines-agent-locks'

function Die([int]$code, [string]$msg) { if ($msg) { [Console]::Error.WriteLine($msg) }; exit $code }

$redisMode = $env:MODULARPIPELINES_AGENT_REDIS_MODE
if (-not $redisMode) { $redisMode = 'local' }
if ($redisMode -notin 'shared', 'local') { Die 2 'MODULARPIPELINES_AGENT_REDIS_MODE must be shared or local' }
$redisEndpoint = $null
if ($redisMode -eq 'shared') {
    $configuredEndpoint = $env:MODULARPIPELINES_AGENT_REDIS_ENDPOINT
    if (-not $configuredEndpoint) {
        Die 2 'shared Redis requires MODULARPIPELINES_AGENT_REDIS_ENDPOINT; see scripts/AgentLocks.md'
    }
    if (-not [Uri]::TryCreate($configuredEndpoint, [UriKind]::Absolute, [ref]$redisEndpoint) -or
        $redisEndpoint.Scheme -notin 'redis', 'rediss' -or -not $redisEndpoint.Host -or
        $redisEndpoint.UserInfo -or $redisEndpoint.Query -or $redisEndpoint.Fragment -or
        $redisEndpoint.AbsolutePath -notin '', '/') {
        Die 2 'Redis endpoint must be redis://host:port or rediss://host:port, without credentials, database, query or fragment'
    }
    # Never reuse tokens from another backend (or the legacy local Docker cache).
    $backend = $redisEndpoint.GetComponents([UriComponents]::SchemeAndServer, [UriFormat]::Unescaped).ToLowerInvariant()
    $backendHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($backend)))
    $stateRoot = Join-Path $stateRoot $backendHash
    if ($env:MODULARPIPELINES_AGENT_REDIS_USERNAME -and -not $env:MODULARPIPELINES_AGENT_REDIS_PASSWORD) {
        Die 2 'Redis username requires MODULARPIPELINES_AGENT_REDIS_PASSWORD'
    }
}
elseif ($env:MODULARPIPELINES_AGENT_REDIS_ENDPOINT) {
    Die 2 'MODULARPIPELINES_AGENT_REDIS_ENDPOINT requires MODULARPIPELINES_AGENT_REDIS_MODE=shared; see scripts/AgentLocks.md'
}

function Get-WorktreeLockMarker {
    # `git config --worktree` aliases shared local config until this extension is
    # enabled. Skip legacy shared markers entirely so they cannot shadow issue branch
    # derivation; every marker written by this version enables the extension first.
    $enabled = (git config --local --bool --get extensions.worktreeConfig 2>$null)
    if ($LASTEXITCODE -ne 0 -or -not $enabled -or $enabled.Trim() -ne 'true') { return $null }

    $marker = (git config --worktree --get agent.lockName 2>$null)
    if ($LASTEXITCODE -ne 0 -or -not $marker) { return $null }
    if (-not (Test-WorktreeLockMarkerOwner -Worktree '.')) { return $null }
    return $marker.Trim()
}

function Set-WorktreeLockMarker([string]$Path) {
    # Linked worktrees share --local config. Enable the extension in that common
    # config, then persist the marker in the target worktree's config.worktree file.
    # `git worktree add` copies the source checkout's config.worktree, so the marker
    # records the worktree it belongs to. The main checkout is shared and is the usual
    # source of new worktrees, so it never receives a marker.
    $top = git -C $Path rev-parse --show-toplevel 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $top) { return }
    $gitDirectory = git -C $Path rev-parse --path-format=absolute --git-dir 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $gitDirectory) { return }
    $commonDirectory = git -C $Path rev-parse --path-format=absolute --git-common-dir 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $commonDirectory) { return }
    if (Test-SameNativePath -Left $gitDirectory -Right $commonDirectory) {
        [Console]::Error.WriteLine("not writing lock marker: $Path is not a linked worktree")
        return
    }
    git -C $Path config --local extensions.worktreeConfig true 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { return }
    git -C $Path config --worktree agent.lockName $LockName 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { return }
    git -C $Path config --worktree agent.lockWorktree ([IO.Path]::GetFullPath($top)) 2>$null | Out-Null
}

function Resolve-OwnerIdentity([string]$Explicit) {
    foreach ($candidate in $Explicit, $env:MODULARPIPELINES_AGENT_LOCK_OWNER_ID, $env:CODEX_THREAD_ID, $env:CLAUDE_CODE_SESSION_ID) {
        if (-not [string]::IsNullOrWhiteSpace($candidate)) { return $candidate.Trim() }
    }
    return $null
}

function Resolve-LockName([string]$Explicit) {
    if ($Explicit) { return $Explicit }
    # 1. marker persisted in the current worktree by a prior `acquire`/`renew -Worktree`.
    $marker = Get-WorktreeLockMarker
    if ($marker) { return $marker }
    # 2. derive issue-<N> from an issue-<N>-<desc> branch (never yields pr-<N>).
    $branch = (git rev-parse --abbrev-ref HEAD 2>$null)
    if ($LASTEXITCODE -eq 0 -and $branch -match '^issue-(\d+)-') { return "issue-$($Matches[1])" }
    return $null
}

$needsOwner = $Verb -in 'acquire', 'release', 'renew', 'status'

if ($Verb -ne 'ping') {
    $LockName = Resolve-LockName $LockName
    if (-not $LockName) {
        Die 2 "cannot resolve lock name: pass -LockName (e.g. pr-1234 / issue-1234), or run inside an issue-<N>-* worktree"
    }
}

if ($needsOwner) {
    $OwnerId = Resolve-OwnerIdentity $OwnerId
    if (-not $OwnerId) {
        Die 2 'cannot resolve lock owner identity: pass -OwnerId or set MODULARPIPELINES_AGENT_LOCK_OWNER_ID (CODEX_THREAD_ID and CLAUDE_CODE_SESSION_ID are used automatically)'
    }

    $ownerIdBytes = [System.Text.Encoding]::UTF8.GetBytes($OwnerId)
    $ownerIdHash = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($ownerIdBytes)).ToLowerInvariant()
    $stateDir = Join-Path $stateRoot $ownerIdHash
    $tokenFile = Join-Path $stateDir ("{0}.token" -f ($LockName -replace '[\\/:*?"<>| ]', '_'))
}
$lockKey = "modularpipelines:agent-lock:$LockName"
$metaKey = "modularpipelines:agent-lock-meta:$LockName"
$deferKey = "modularpipelines:agent-defer:$LockName"

# Stop Redis after ten minutes with no caller and no held lock: one always-running
# container keeps Docker's whole VM in memory. Every verb starts it again, and the
# append-only file keeps locks and deferrals. The watcher opens one connection per
# check, so any larger step in the count means a caller used Redis.
$redisCommand = @'
(
  idle=0 last=0
  while sleep 60; do
    set -- $(printf 'INFO stats\nKEYS *:agent-lock:*\n' | redis-cli | tr -d '\r' |
      awk -F: '/^total_connections_received:/ { seen = $2 } /:agent-lock:/ { held = 1 } END { print seen + 0, held + 0 }')
    if [ $1 -eq $((last + 1)) ] && [ $2 -eq 0 ]; then idle=$((idle + 1)); else idle=0; fi
    last=$1
    [ $idle -lt 10 ] || redis-cli shutdown
  done
) &
exec docker-entrypoint.sh redis-server --save '' --appendonly yes --appendfsync everysec
'@.Replace("`r", '')

function Ensure-AgentRedis {
    # One inspect tells missing vs stopped vs running: error exit = missing,
    # 'false' = stopped, 'true' = running. Warm path (the common loop case) costs
    # this single call — no separate `docker ps` or a redundant PING; the verb's
    # own Redis command is the connectivity check.
    $state = docker inspect -f '{{.State.Running}} {{join .Args " "}}' $redisContainer 2>$null
    $found = $LASTEXITCODE -eq 0
    if ($found -and $state -like 'true *') { return }

    # Locks and deferral records must survive a Docker restart, or a restart strips every
    # running unit of its lock. A stopped container holds no data in memory, so replacing
    # one created without the append-only file loses nothing. Only a plain `redis-server`
    # command is replaced; `docker rm` without -f refuses a container that another caller
    # has just started.
    if ($found -and ([string]$state -split ' ')[1] -eq 'redis-server' -and $state -notlike '*--appendonly yes*') {
        docker rm $redisContainer 2>$null | Out-Null
        # Another caller may have removed or replaced it first; act on what exists now.
        $state = docker inspect -f '{{.State.Running}} {{join .Args " "}}' $redisContainer 2>$null
        $found = $LASTEXITCODE -eq 0
    }
    if (-not $found) {
        docker run -d --name $redisContainer --restart no -v "${redisContainer}-data:/data" redis:7-alpine `
            sh -c $redisCommand 2>$null | Out-Null
    }
    else {
        docker start $redisContainer | Out-Null
    }
    # Cold start only: the container may not be answering yet, so confirm.
    if ((docker exec $redisContainer redis-cli PING) -ne 'PONG') {
        Die 1 "redis PING failed on $redisContainer"
    }
}

function Read-RedisReply([IO.Stream]$Stream) {
    $prefix = $Stream.ReadByte()
    if ($prefix -lt 0) { throw 'Redis disconnected' }
    $line = [IO.MemoryStream]::new()
    try {
        while ($true) {
            $value = $Stream.ReadByte()
            if ($value -lt 0) { throw 'Redis disconnected' }
            if ($value -eq 13) {
                if ($Stream.ReadByte() -ne 10) { throw 'Invalid Redis line ending' }
                break
            }
            if ($line.Length -ge 1048576) { throw 'Redis reply too large' }
            $line.WriteByte([byte]$value)
        }
        $text = [Text.Encoding]::UTF8.GetString($line.ToArray())
    } finally { $line.Dispose() }
    switch ([char]$prefix) {
        '+' { return $text }
        ':' { return $text }
        '-' { throw 'Redis rejected command' }
        '$' {
            $length = [int]$text
            if ($length -eq -1) { return '' }
            if ($length -lt 0 -or $length -gt 1048576) { throw 'Invalid Redis bulk length' }
            $bytes = [byte[]]::new($length)
            $offset = 0
            while ($offset -lt $length) {
                $read = $Stream.Read($bytes, $offset, $length - $offset)
                if ($read -eq 0) { throw 'Redis disconnected' }
                $offset += $read
            }
            if ($Stream.ReadByte() -ne 13 -or $Stream.ReadByte() -ne 10) { throw 'Invalid Redis bulk ending' }
            return [Text.Encoding]::UTF8.GetString($bytes)
        }
        '*' {
            $count = [int]$text
            if ($count -lt 0 -or $count -gt 10000) { throw 'Invalid Redis array length' }
            for ($index = 0; $index -lt $count; $index++) { Read-RedisReply $Stream }
        }
        default { throw 'Unsupported Redis reply' }
    }
}

function Send-RedisCommand([IO.Stream]$Stream, [string[]]$Arguments) {
    $request = [IO.MemoryStream]::new()
    try {
        $header = [Text.Encoding]::UTF8.GetBytes("*$($Arguments.Count)`r`n")
        $request.Write($header)
        foreach ($argument in $Arguments) {
            $bytes = [Text.Encoding]::UTF8.GetBytes($argument)
            $header = [Text.Encoding]::UTF8.GetBytes("`$$($bytes.Length)`r`n")
            $request.Write($header)
            $request.Write($bytes)
            $request.Write([byte[]]@(13, 10))
        }
        $request.Position = 0
        $request.CopyTo($Stream)
        $Stream.Flush()
        Read-RedisReply $Stream
    } finally { $request.Dispose() }
}

function Invoke-SharedRedis([string[]]$Arguments) {
    $client = [Net.Sockets.TcpClient]::new()
    $stream = $null
    try {
        $port = $redisEndpoint.Port
        if ($port -eq -1) { $port = 6379 }
        if (-not $client.ConnectAsync($redisEndpoint.DnsSafeHost, $port).Wait(5000)) { throw 'Redis connection timed out' }
        $stream = $client.GetStream()
        $stream.ReadTimeout = 5000
        $stream.WriteTimeout = 5000
        if ($redisEndpoint.Scheme -eq 'rediss') {
            $stream = [Net.Security.SslStream]::new($stream, $false)
            if (-not $stream.AuthenticateAsClientAsync($redisEndpoint.DnsSafeHost).Wait(5000)) { throw 'Redis TLS timed out' }
        }
        if ($env:MODULARPIPELINES_AGENT_REDIS_PASSWORD) {
            $auth = @('AUTH', $env:MODULARPIPELINES_AGENT_REDIS_PASSWORD)
            if ($env:MODULARPIPELINES_AGENT_REDIS_USERNAME) {
                $auth = @('AUTH', $env:MODULARPIPELINES_AGENT_REDIS_USERNAME, $env:MODULARPIPELINES_AGENT_REDIS_PASSWORD)
            }
            if ((Send-RedisCommand $stream $auth) -cne 'OK') { throw 'Redis authentication failed' }
        }
        (Send-RedisCommand $stream $Arguments) -join "`n"
    }
    catch {
        # Neither server error text nor exceptions may expose credentials or tokens.
        Die 1 'shared Redis command failed; no local fallback (check endpoint, credentials, TLS and connectivity)'
    }
    finally {
        if ($stream) { $stream.Dispose() }
        $client.Dispose()
    }
}

function Redis {
    if ($redisMode -eq 'shared') { return Invoke-SharedRedis $args }
    $output = & docker exec $redisContainer redis-cli --raw -e @args
    if ($LASTEXITCODE -ne 0) { Die 1 "redis command failed on $redisContainer" }
    ($output | Out-String).Trim()
}

function New-Meta([string]$Token) {
    @{
        lockVersion     = 4
        lockBackend     = 'redis'
        lockName        = $LockName
        token           = $Token
        pid             = $PID
        startedAt       = (Get-Date).ToString('o')
        lastRenewedAt   = (Get-Date).ToString('o')
        worktree        = $Worktree
    } | ConvertTo-Json -Compress
}

function Read-Token {
    $t = (Get-Content -LiteralPath $tokenFile -Raw -ErrorAction SilentlyContinue)
    if ($t) { $t.Trim() } else { $null }
}

if ($redisMode -eq 'local') { Ensure-AgentRedis }

switch ($Verb) {

    'acquire' {
        $token = [Guid]::NewGuid().ToString('N')
        # Lock + meta set atomically in one round-trip: SET NX, then write meta only
        # if we won the lock. Returns 1 on acquire, 0 if already held.
        $script = "if redis.call('SET', KEYS[1], ARGV[1], 'NX', 'EX', ARGV[3]) then redis.call('SET', KEYS[2], ARGV[2], 'EX', ARGV[3]); return 1; else return 0; end"
        if ((Redis EVAL $script 2 $lockKey $metaKey $token (New-Meta $token) $lockTtlSeconds) -ne '1') { Die 3 'HELD' }
        New-Item -ItemType Directory -Force $stateDir | Out-Null
        Set-Content -LiteralPath $tokenFile -Value $token -NoNewline
        # If the worktree already exists at acquire time, write the auto-derive marker.
        if ($Worktree) { Set-WorktreeLockMarker $Worktree }
        Write-Output $token
        exit 0
    }

    'renew' {
        # OPTIONAL — not periodic. Re-arm the TTL for a unit that may outlive it, and/or
        # persist the auto-derive marker via -Worktree. Skip entirely for normal units.
        $token = Read-Token
        if (-not $token) { Die 1 "no cached token for $LockName" }
        # Re-arm TTL on lock + meta only if we still own the token. A free lock means Redis
        # lost the key (a restart, or a unit that ran past the TTL) and no one else took
        # the item, so take it back with the same token. Another owner's lock is LOST.
        $script = "local held = redis.call('GET', KEYS[1]); if held == ARGV[1] or (not held and redis.call('SET', KEYS[1], ARGV[1], 'NX', 'EX', ARGV[2])) then local meta = cjson.decode(ARGV[3]); local previous = redis.call('GET', KEYS[2]); if meta.worktree == '' and previous then meta.worktree = cjson.decode(previous).worktree; end; redis.call('EXPIRE', KEYS[1], ARGV[2]); redis.call('SET', KEYS[2], cjson.encode(meta), 'EX', ARGV[2]); return 1; else return 0; end"
        if ((Redis EVAL $script 2 $lockKey $metaKey $token $lockTtlSeconds (New-Meta $token)) -ne '1') {
            Die 4 'LOST'
        }
        if ($Worktree) { Set-WorktreeLockMarker $Worktree }
        exit 0
    }

    'release' {
        $token = Read-Token
        if (-not $token) { Die 1 "no cached token for $LockName" }
        # Verify ownership and renew the lease before touching the checkout. Keep the
        # lock held through removal so a new owner cannot reuse its path midway.
        $prepare = "if redis.call('GET', KEYS[1]) == ARGV[1] then redis.call('EXPIRE', KEYS[1], ARGV[2]); redis.call('EXPIRE', KEYS[2], ARGV[2]); return redis.call('GET', KEYS[2]) or '{}'; else return ''; end"
        $metadata = Redis EVAL $prepare 2 $lockKey $metaKey $token $lockTtlSeconds
        if (-not $metadata) {
            Remove-Item -LiteralPath $tokenFile -ErrorAction SilentlyContinue
            Die 5 'STALE'
        }
        try {
            $recordedWorktree = ($metadata | ConvertFrom-Json).worktree
            if ($recordedWorktree) {
                . (Join-Path $PSScriptRoot 'Remove-ReleasedWorktree.ps1')
                Remove-ReleasedWorktree -Worktree $recordedWorktree -LockName $LockName
            }
        } catch {
            # File locks, dirty trees and inspection failures must not strand ownership.
            [Console]::Error.WriteLine("Worktree retained: $($_.Exception.Message)")
        }
        # Delete lock + meta only if we still own the token; never clobber otherwise.
        $script = "if redis.call('GET', KEYS[1]) == ARGV[1] then redis.call('DEL', KEYS[2]); return redis.call('DEL', KEYS[1]); else return 0; end"
        $released = Redis EVAL $script 2 $lockKey $metaKey $token
        Remove-Item -LiteralPath $tokenFile -ErrorAction SilentlyContinue
        if ($released -ne '1') { Die 5 'STALE' }
        exit 0
    }

    'status' {
        $held = Redis GET $lockKey
        if (-not $held) { Write-Output 'FREE'; exit 0 }
        if ($held -eq (Read-Token)) { Write-Output 'HELD-BY-ME' } else { Write-Output 'HELD' }
        exit 0
    }

    'ping' {
        if ((Redis PING) -ne 'PONG') { Die 1 "redis PING failed on $redisContainer" }
        exit 0
    }

    'defer' {
        if (-not $Fingerprint) { Die 2 'defer requires -Fingerprint' }
        if ((Redis SET $deferKey $Fingerprint EX $DeferSeconds) -ne 'OK') { Die 1 "could not record deferral for $LockName" }
        exit 0
    }

    'undefer' {
        if ((Redis DEL $deferKey) -notmatch '^[01]$') { Die 1 "could not drop deferral for $LockName" }
        exit 0
    }

    'held' {
        # Read only occupancy, never ownership tokens.
        $names = @($LockName -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        if (-not $names.Count) { exit 0 }
        $keys = @($names | ForEach-Object { "modularpipelines:agent-lock:$_" })
        Redis EVAL "local r = {}; for i,k in ipairs(KEYS) do if redis.call('EXISTS',k)==1 then r[#r+1]=ARGV[i] end end return r" $keys.Count @keys @names
        exit 0
    }
    'deferred' {
        # Accepts a comma-separated list so a survey checks every candidate in one call.
        # Prints one `<lock name>=<fingerprint>` line per recorded deferral.
        $names = @($LockName -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        $keys = @($names | ForEach-Object { "modularpipelines:agent-defer:$_" })
        $script = "local r = {}; for i, k in ipairs(KEYS) do local v = redis.call('GET', k); if v then r[#r + 1] = ARGV[i] .. '=' .. v; end; end; return r"
        $recorded = Redis EVAL $script $keys.Count @keys @names
        if ($recorded) { Write-Output $recorded }
        exit 0
    }
}
