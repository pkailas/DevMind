# ── dm-watch: live terminal view of DevMind delegated tasks ──────────────────
#
#   dm-watch                        follow one running job to its end, then the next one;
#                                   other jobs starting/finishing show as one-line notices
#   dm-watch -Job job-141           only that job; exits when it ends (or at once if it has)
#   dm-watch -Slot 2 [-Backend 007] only the jobs on that slot (slots count from 0)
#   dm-watch -Grid [-Backend 007]   one Windows Terminal window, one pane per slot (max 8)
#   Ctrl+C                          stop watching (never affects the running jobs)
#
# -Backend defaults to "defaultBackend" in devmind.json. -TasksDir and -ConfigPath
# point at another tasks folder / devmind.json (used for testing).
#
# A job is running while its marker _active_<job_id>.json exists and the marker's process
# is alive. The server writes the marker, streams the transcript, deletes the marker and
# only then writes <job_id>.result.json.
#
# Keep this file UTF-8 WITH BOM: Windows PowerShell 5.1 misreads the box characters without it.

[CmdletBinding(PositionalBinding = $false)]
param(
    [string]$Job,
    [int]$Slot = -1,
    [string]$Backend,
    [switch]$Grid,
    [string]$TasksDir,
    [string]$ConfigPath
)

$tasks = if ($TasksDir) { $TasksDir }
         elseif ($env:DEVMIND_TASKS_DIR) { $env:DEVMIND_TASKS_DIR }
         else { Join-Path $env:TEMP 'devmind\tasks' }
$config = if ($ConfigPath) { $ConfigPath }
          elseif ($env:DEVMIND_GLOBAL_DIR) { Join-Path $env:DEVMIND_GLOBAL_DIR 'devmind.json' }
          else { Join-Path $env:APPDATA 'devmind\devmind.json' }

$atLineStart = $true   # is the cursor at the start of a line? (transcripts stop mid-line)
$markerFiles = @()     # last good listing of the marker files
$markerCache = @{}     # marker path -> last good parse
$staleShown  = @{}     # job id -> $true once its stale marker was reported
$shown       = @{}     # transcript path -> read position + UTF-8 decoder
$others      = @{}     # job id -> running job plain mode knows about
$buffer      = New-Object byte[] 65536
$chars       = New-Object char[] ([Text.Encoding]::UTF8.GetMaxCharCount($buffer.Length))

# ── Output ───────────────────────────────────────────────────────────────────

function Write-Line([string]$text, [string]$color) {
    if (-not $script:atLineStart) { Write-Host '' }
    Write-Host $text -ForegroundColor $color
    $script:atLineStart = $true
}

function Set-Title([string]$title) {
    try { $Host.UI.RawUI.WindowTitle = $title } catch { }
}

# ── Files ────────────────────────────────────────────────────────────────────

# Shares everything, delete included, so watching never blocks the server's own file work.
function Open-Shared([string]$path) {
    [IO.File]::Open($path, 'Open', 'Read', 'ReadWrite, Delete')
}

function Read-Json([string]$path) {
    try {
        $reader = New-Object IO.StreamReader((Open-Shared $path), [Text.Encoding]::UTF8)
        try { $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    } catch { }   # missing or mid-write: $null
}

function Read-Result([string]$id) { Read-Json (Join-Path $tasks "$id.result.json") }
function Read-State([string]$id)  { Read-Json (Join-Path $tasks "$id.state.json") }

function Find-Transcript([string]$id) {
    Get-ChildItem -LiteralPath $tasks -Filter "$id-*.log" -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
}

# Prints what was added to a transcript since the last call. The decoder is kept with the
# position, so a character split across two reads comes out whole.
function Write-NewText([string]$path) {
    if (-not $path) { return }
    if (-not $shown[$path]) { $shown[$path] = @{ Pos = 0L; Decoder = [Text.Encoding]::UTF8.GetDecoder() } }
    $s = $shown[$path]
    try {
        $fs = Open-Shared $path
        try {
            if ($fs.Length -lt $s.Pos) { $s.Pos = 0L; $s.Decoder.Reset() }   # rewritten: start over
            [void]$fs.Seek($s.Pos, 'Begin')
            while (($n = $fs.Read($buffer, 0, $buffer.Length)) -gt 0) {
                $count = $s.Decoder.GetChars($buffer, 0, $n, $chars, 0)
                $text = New-Object string ($chars, 0, $count)
                if ($s.Pos -eq 0) { $text = $text.TrimStart([char]0xFEFF) }
                $s.Pos += $n
                if ($text) {
                    Write-Host -NoNewline $text
                    $script:atLineStart = $text.EndsWith("`n")
                }
            }
        } finally { $fs.Dispose() }
    } catch { }   # not there yet, or a passing share violation: retried on the next poll
}

# ── Jobs ─────────────────────────────────────────────────────────────────────

# From a marker, state file or result file. Backend/slot are absent on older servers and
# slot is null on the "default" backend; such a job simply has no Where.
function ConvertTo-Job($m) {
    $where = if ($m.backend -and $null -ne $m.slot) { "$($m.backend) slot $($m.slot)" } else { '' }
    $repo  = if ($m.working_dir) { [IO.Path]::GetFileName($m.working_dir.TrimEnd('\', '/')) } else { '' }
    [pscustomobject]@{
        Id         = $m.job_id
        Backend    = $m.backend
        Slot       = $m.slot
        Where      = $where
        Repo       = $repo
        Label      = @($where, $repo | Where-Object { $_ }) -join ', '
        Started    = [string]$m.started_at_utc
        Transcript = if ($m.transcript) { $m.transcript } else { Find-Transcript $m.job_id }
    }
}

# The pid must be alive and, when recorded, its start time must match (pid reuse) - the
# same rule as JobProcess.IsAlive in the server.
function Test-OwnerAlive($m) {
    try { $p = [Diagnostics.Process]::GetProcessById([int]$m.pid) } catch { return $false }
    try {
        $recorded = [datetime]::Parse([string]$m.process_start_utc, [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]'AssumeUniversal, AdjustToUniversal')
        return [math]::Abs(($p.StartTime.ToUniversalTime() - $recorded).TotalSeconds) -le 2
    } catch { return $true }   # no start time recorded or readable: the pid decides
    finally { $p.Dispose() }
}

function Test-Wanted($j) {
    if ($Job) { return $j.Id -eq $Job }
    if ($Slot -ge 0) { return $j.Slot -eq $Slot -and $j.Backend -eq $Backend }
    return $true
}

# Every running job, newest first. A dead owner's marker is reported once and is not running.
function Get-LiveJobs {
    try { $script:markerFiles = [IO.Directory]::GetFiles($tasks, '_active*.json') }
    catch { }   # keep the last listing
    $live = foreach ($file in $script:markerFiles) {
        $m = Read-Json $file
        if ($m.job_id) { $markerCache[$file] = $m } else { $m = $markerCache[$file] }
        if (-not $m) { continue }
        $j = ConvertTo-Job $m
        if (Test-OwnerAlive $m) { $j }
        elseif (-not $staleShown[$j.Id] -and (Test-Wanted $j)) {
            $staleShown[$j.Id] = $true
            Write-Line "── $($j.Id) stale marker (server crashed?) ──" Yellow
        }
    }
    $live | Sort-Object Started -Descending
}

# -Job for a job with no live marker: is it still queued (or just changing state)?
function Test-Pending([string]$id) {
    $s = Read-State $id
    $s -and $s.state -in 'queued', 'running' -and (Test-OwnerAlive $s) -and -not (Read-Result $id)
}

# -Job for a job that is over: whatever its files still say, or $null when there are none.
function Get-PastJob([string]$id) {
    $m = Read-State $id
    if (-not $m) { $m = Read-Result $id }
    if (-not $m -and (Find-Transcript $id)) { $m = [pscustomobject]@{ job_id = $id } }
    if ($m) { ConvertTo-Job $m }
}

# Final state, iterations, elapsed and token usage (tokens_* only when the server reported
# them). The result file follows the marker's deletion, so give it a few seconds.
function Write-Completion([string]$id) {
    $r = $null
    $tries = if ($staleShown[$id]) { 1 } else { 10 }
    for ($i = 0; $i -lt $tries -and -not $r; $i++) {
        if ($i) { Start-Sleep -Milliseconds 500 }
        $r = Read-Result $id
    }
    $stamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    if (-not $r) {
        $s = (Read-State $id).state
        $state = if ($s -and $s -notin 'queued', 'running') { "state: $s, " } else { '' }
        $word = if ($staleShown[$id]) { 'ENDED' } else { 'COMPLETE' }
        Write-Line "── $stamp  $id $word (${state}no result file found) ──" Yellow
        return
    }
    $color = if ($r.state -eq 'done') { 'Green' } else { 'Red' }
    $mins  = [math]::Round([double]$r.elapsed_seconds / 60, 1)
    $tok = ''
    if ($null -ne $r.tokens_in_total -or $null -ne $r.tokens_out) {
        $in  = if ($null -ne $r.tokens_in_total) { ([long]$r.tokens_in_total).ToString('N0') } else { '?' }
        $new = if ($null -ne $r.tokens_in_new) { " ($(([long]$r.tokens_in_new).ToString('N0')) new$(if ($r.tokens_in_new_partial) { ', partial' }))" } else { '' }
        $out = if ($null -ne $r.tokens_out) { ([long]$r.tokens_out).ToString('N0') } else { '?' }
        $tok = ", tokens in $in$new / out $out"
    }
    Write-Line "── $stamp  $id COMPLETE — state: $($r.state), $($r.iterations) iterations, $mins min$tok ──" $color
    if ($r.incomplete_reasons) {
        Write-Line "   reasons: $(($r.incomplete_reasons | Select-Object -First 2) -join ' | ')" Red
    }
}

# Plain mode: one line when a job other than the followed one starts or finishes.
function Show-OtherJobs($live, [string]$followId, [string]$verb) {
    foreach ($j in $live) {
        if ($others[$j.Id]) { continue }
        $others[$j.Id] = @{ Label = $j.Label; Deadline = $null }
        if ($j.Id -ne $followId) { Write-Line "── $($j.Id) $verb ($($j.Label)) ──" DarkCyan }
    }
    foreach ($id in @($others.Keys)) {
        if ($live.Id -contains $id) { continue }
        # The followed job gets a COMPLETE line; a crashed one already got its stale line.
        if ($id -eq $followId -or $staleShown[$id]) { $others.Remove($id); continue }
        $o = $others[$id]
        if (-not $o.Deadline) { $o.Deadline = (Get-Date).AddSeconds(5) }
        $r = Read-Result $id
        if ($r -or (Get-Date) -gt $o.Deadline) {
            $state = if ($r) { $r.state } else { 'no result file' }
            Write-Line "── $id finished: $state ($($o.Label)) ──" $(if ($state -eq 'done') { 'DarkGreen' } else { 'Red' })
            $others.Remove($id)
        }
    }
}

# ── Backends and the grid ────────────────────────────────────────────────────

# A usable backend from devmind.json (it needs an endpoint; slots clamp to 1-16, as in the
# server), or $null.
function Get-Backend($cfg, [string]$name) {
    foreach ($p in $cfg.backends.PSObject.Properties) {
        if ($p.Name.Trim() -ne $name -or -not "$($p.Value.endpoint)".Trim()) { continue }
        $n = $p.Value.slots -as [int]
        return [pscustomobject]@{ Name = $p.Name.Trim(); Slots = [math]::Min(16, [math]::Max(1, $n)) }
    }
}

# wt takes an unescaped ';' as "next command", even inside quotes.
function Format-WtValue([string]$value) { '"' + $value.TrimEnd('\').Replace(';', '\;') + '"' }

# The wt.exe calls that build the grid: two rows, slots left to right then down (4 slots:
# 0 1 / 2 3); 2 slots sit side by side and an odd count leaves the last column undivided.
# -V puts the new pane on the right, -H below. Columns are made first, left to right, so the
# pane id of each is its slot number; then each column is divided. Every split names the pane
# it divides and is a call of its own: a new pane takes the focus a moment late, and in one
# long command that moved the next split to the wrong column.
function Get-WtCalls([string]$name, [int]$count, [string]$scriptPath, [string]$extra, [string]$window) {
    $pane = {
        param($i)
        "--title $(Format-WtValue "$name slot $i") powershell.exe -NoProfile -ExecutionPolicy Bypass " +
        "-File $(Format-WtValue $scriptPath) -Slot $i -Backend $(Format-WtValue $name)$extra"
    }
    $cols = if ($count -le 2) { $count } else { [int][math]::Ceiling($count / 2) }
    "-w $window new-tab $(& $pane 0)"
    for ($c = 1; $c -lt $cols; $c++) {
        $size = (($cols - $c) / ($cols - $c + 1)).ToString('0.###', [Globalization.CultureInfo]::InvariantCulture)
        "-w $window focus-pane -t $($c - 1) ; split-pane -V -s $size $(& $pane $c)"
    }
    for ($c = 0; $cols + $c -lt $count; $c++) {
        "-w $window focus-pane -t $c ; split-pane -H -s 0.5 $(& $pane ($cols + $c))"
    }
}

# Opens the grid; returns why it could not, or nothing when it did.
function Start-Grid($target) {
    if (-not $target) { return "no usable backend '$Backend' in $config" }
    if ($target.Slots -eq 1) { return "$($target.Name) has 1 slot" }
    $wt = Get-Command wt.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $wt) { return 'Windows Terminal (wt.exe) not found' }
    if ($target.Slots -gt 8) { Write-Line "$($target.Name) has $($target.Slots) slots; showing 0 to 7." Yellow }
    $extra = ''
    if ($TasksDir)   { $extra += " -TasksDir $(Format-WtValue (Convert-Path -LiteralPath $TasksDir))" }
    if ($ConfigPath) { $extra += " -ConfigPath $(Format-WtValue (Convert-Path -LiteralPath $ConfigPath))" }
    $window = "dm-watch-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
    try {
        foreach ($call in Get-WtCalls $target.Name ([math]::Min(8, $target.Slots)) $PSCommandPath $extra $window) {
            Start-Process -FilePath $wt.Source -ArgumentList $call -ErrorAction Stop
            Start-Sleep -Milliseconds 1000
        }
    }
    catch { return "Windows Terminal did not start: $($_.Exception.Message)" }
}

# ── Main ─────────────────────────────────────────────────────────────────────

$jobGiven  = $PSBoundParameters.ContainsKey('Job')
$slotGiven = $PSBoundParameters.ContainsKey('Slot')
$problem =
    if ([int]$jobGiven + [int]$slotGiven + [int][bool]$Grid -gt 1) { 'use only one of -Job, -Slot and -Grid' }
    elseif ($Backend -and -not $slotGiven -and -not $Grid) { '-Backend needs -Slot or -Grid' }
    elseif ($slotGiven -and $Slot -lt 0) { '-Slot counts from 0' }
    elseif ($jobGiven -and $Job -notmatch '^[\w-]+$') { "'$Job' is not a job id" }
if ($problem) { Write-Line "dm-watch: $problem" Red; exit 1 }

if ($slotGiven -or $Grid) {
    $cfg = Read-Json $config
    if (-not $Backend) { $Backend = "$($cfg.defaultBackend)".Trim() }
    $target = Get-Backend $cfg $Backend
}
if ($Grid) {
    $why = Start-Grid $target
    if (-not $why) { exit 0 }
    Write-Line "No grid: $why. Following in this window." Yellow
}
if ($slotGiven) {
    if (-not $Backend) { Write-Line "dm-watch: no defaultBackend in $config; add -Backend" Red; exit 1 }
    if (-not $target) { Write-Line "$Backend is not a usable backend in $config; watching anyway." Yellow }
    elseif ($Slot -ge $target.Slots) { Write-Line "$($target.Name) has slots 0 to $($target.Slots - 1); watching $Slot anyway." Yellow }
    if ($target) { $Backend = $target.Name }
}

$plain = -not $jobGiven -and -not $slotGiven
$name  = if ($jobGiven) { $Job } elseif ($slotGiven) { "$Backend slot $Slot" } else { 'dm-watch' }
$waitText = if ($jobGiven) { "${Job}: queued, waiting" }
            elseif ($slotGiven) { "${name}: idle, waiting" }
            else { 'idle, waiting for the next job' }

Write-Line 'dm-watch — Ctrl+C to stop (jobs keep running)' DarkGray
$oldTitle = try { $Host.UI.RawUI.WindowTitle } catch { }
$follow = $null
$idle = $false
$verb = 'running'
try {
    while ($true) {
        $live = @(Get-LiveJobs)
        if (-not $follow) {
            $follow = $live | Where-Object { Test-Wanted $_ } | Select-Object -First 1
            if (-not $follow -and $jobGiven -and -not (Test-Pending $Job)) {
                $follow = Get-PastJob $Job
                if (-not $follow) { Write-Line "dm-watch: unknown job $Job (nothing in $tasks)" Red; exit 1 }
            }
            if ($follow) {
                $idle = $false
                Write-Line "── $(@($follow.Id, $follow.Where, $follow.Repo | Where-Object { $_ }) -join ' · ') ──" Cyan
                Set-Title "$(if ($follow.Where) { $follow.Where } else { 'dm-watch' }): $($follow.Id) $($follow.Repo)".TrimEnd()
            }
        }
        if ($plain) { Show-OtherJobs $live $follow.Id $verb; $verb = 'started' }
        if ($follow) {
            Write-NewText $follow.Transcript
            # $live is older than that read, so a job missing from it has been shown to its end.
            if ($live.Id -notcontains $follow.Id) {
                Write-Completion $follow.Id
                if ($jobGiven) { exit 0 }
                $follow = $null
                continue
            }
        }
        elseif (-not $idle -and $others.Count -eq 0) {
            $idle = $true
            Write-Line "── $waitText ──" Green
            Set-Title "${name}: $(if ($jobGiven) { 'queued' } else { 'idle' })"
        }
        Start-Sleep -Milliseconds 400
    }
}
finally { if ($oldTitle) { Set-Title $oldTitle } }
