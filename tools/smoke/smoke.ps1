# ============================================================
# DataSys isolated smoke test (lives in the repo since v1.9; pack.cmd runs it automatically).
# Usage: powershell -File tools\smoke\smoke.ps1 [-Version 2.0.3]  (zip: publish\DataSys.App-<Version>.zip) (real exe from zip).
# UTF-8 with BOM REQUIRED (Chinese log matching; engine log
# file is UTF-8, read here with -Encoding UTF8).
# All paths are per-run %TEMP% sandboxes; every exit path
# kills the app, lock and writer processes; sandbox kept on
# failure with diagnostics.
# ============================================================
param([string]$Version = '2.0.3')
$ErrorActionPreference = 'Continue'
$stamp   = Get-Date -Format 'yyyyMMdd-HHmmss'
$root    = Join-Path $env:TEMP ("datasync-smoke-" + $stamp)
$appDir  = Join-Path $root 'app'
$homeDir = Join-Path $root 'home'
$a       = Join-Path $root 'A'
$b       = Join-Path $root 'B'
$aslow   = Join-Path $root 'Aslow'
$a2      = Join-Path $root 'A2'
$b2      = Join-Path $root 'B2'
$a3      = Join-Path $root 'A3'
$b3      = Join-Path $root 'B3'
$bslow   = Join-Path $root 'Bslow'
$alive   = Join-Path $root 'Alive'
$blive   = Join-Path $root 'Blive'
$a4      = Join-Path $root 'A4'
$b4      = Join-Path $root 'B4'
$a5      = Join-Path $root 'A5'
$b5      = Join-Path $root 'B5'
$a6      = Join-Path $root 'A6'
$b6      = Join-Path $root 'B6'
foreach ($d in @($appDir,$homeDir,$a,$b,$aslow,$bslow,$alive,$blive,$a2,$b2,$a3,$b3,$a4,$b4,$a5,$b5,$a6,$b6)) {
  New-Item -ItemType Directory -Path $d -Force | Out-Null
}

$zip    = Join-Path (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'publish') ('DataSys.App-' + $Version + '.zip')
$script:failed = 0
$script:proc = $null
$script:helpers = @()   # lock / writer powershell processes
$script:deniedDirs = @()

function Check($name, $cond) {
  if ($cond) { Write-Host ("PASS " + $name) }
  else { Write-Host ("FAIL " + $name); $script:failed++ }
}
function WaitUntil([scriptblock]$cond, [int]$sec) {
  $deadline = (Get-Date).AddSeconds($sec)
  while ((Get-Date) -lt $deadline) {
    if (& $cond) { return $true }
    Start-Sleep -Milliseconds 400
  }
  return (& $cond)
}
function Get-LogLines {
  $log = Get-ChildItem (Join-Path $homeDir 'logs') -Filter 'sync-*.log' -ErrorAction SilentlyContinue |
         Sort-Object LastWriteTime | Select-Object -Last 1
  if ($log) { return (Get-Content $log.FullName -Encoding UTF8 -ErrorAction SilentlyContinue) }
  return @()
}
function Log-FailureWarnCount {   # WARN lines reporting a NON-ZERO action failure count
  $n = 0
  foreach ($l in (Get-LogLines)) {
    if ($l -match '\[WARN\].*?(\d+) 个动作失败' -and [int]$Matches[1] -gt 0) { $n++ }
  }
  return $n
}
function Hist-Count([string]$task) {   # archived versions of one task (history is on by default)
  $d = Join-Path $homeDir ('state\history\' + $task)
  if (Test-Path $d) { return @(Get-ChildItem $d -Recurse -File -ErrorAction SilentlyContinue).Count }
  return 0
}
function Incr-NoteCount([string]$task) {   # incremental passes logged for one task ("增量：重扫 N/M 个目录")
  $n = @(Get-LogLines | Where-Object { $_.Contains('任务 ' + $task + '：增量：重扫') }).Count
  return $n
}
function Stop-App {
  if ($script:proc -and -not $script:proc.HasExited) {
    try { $script:proc.Kill() } catch {}
  }
  Get-Process -Name 'DataSys.App' -ErrorAction SilentlyContinue | ForEach-Object {
    try { if ($_.Path -like "$root*") { $_.Kill() } } catch {}
  }
}
function Release-All {
  foreach ($p in $script:helpers) {
    try { if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } } catch {}
  }
  $script:helpers = @()
  foreach ($d in $script:deniedDirs) {
    $acct = "$env:USERDOMAIN\$env:USERNAME"
    & icacls.exe $d /remove:d $acct | Out-Null
  }
  $script:deniedDirs = @()
}
# detached helper process holding a file open. share: 'None' blocks all; 'Read' blocks writes.
function Start-Lock([string]$path, [string]$share, [int]$holdSec) {
  $env:DSLOCKPATH = $path; $env:DSLOCKSHARE = $share; $env:DSLOCKHOLD = [string]$holdSec
  $cmd = '$fs=[System.IO.File]::Open($env:DSLOCKPATH,''Open'',''Read'',$env:DSLOCKSHARE); Start-Sleep -Seconds ([int]$env:DSLOCKHOLD); $fs.Dispose()'
  $p = Start-Process powershell -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile','-Command', $cmd
  $script:helpers += $p
}
# a write-share lock can only be detected by trying to open for WRITE
function Wait-LockConfirmed([string]$path) {
  foreach ($i in 1..100) {
    try { $t=[System.IO.File]::Open($path,'Open','ReadWrite','None'); $t.Dispose(); Start-Sleep -Milliseconds 50 }
    catch { return $true }
  }
  return $false
}
function Wait-Unlocked([string]$path) {
  foreach ($i in 1..100) {
    try { $t=[System.IO.File]::Open($path,'Open','ReadWrite','None'); $t.Dispose(); return $true }
    catch { Start-Sleep -Milliseconds 100 }
  }
  return $false
}
function Append-WithRetry([string]$path, [byte[]]$data) {
  foreach ($i in 1..250) {
    try {
      $fs=[System.IO.File]::Open($path,'Append','Write','Read')
      $fs.Write($data, 0, $data.Length)
      $fs.Dispose()
      return $true
    } catch { Start-Sleep -Milliseconds 20 }
  }
  return $false
}
function Dump-Diagnostics {
  Write-Host '--- diagnostics ---'
  $ld = Join-Path $homeDir 'logs'
  Get-ChildItem $ld -ErrorAction SilentlyContinue | ForEach-Object { Write-Host ("log-file: " + $_.Name + " " + $_.Length + "B") }
  $hd = Join-Path $homeDir 'state\history'
  if (Test-Path $hd) { Get-ChildItem $hd -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object { Write-Host ("hist: " + $_.FullName.Substring($hd.Length)) } }
  $lines = Get-LogLines
  Write-Host ("log-lines=" + $lines.Count)
  $lines | Select-Object -First 200 | ForEach-Object { Write-Host ("| " + $_) }
}

Write-Host ("sandbox: " + $root)

# ---------- setup ----------
Expand-Archive -Path $zip -DestinationPath $appDir -Force
$exe = Get-ChildItem $appDir -Recurse -Filter 'DataSys.App.exe' | Select-Object -First 1
if (-not $exe) { Write-Host 'FAIL exe-not-found-in-zip'; exit 1 }
$exePath = $exe.FullName
$ver = (Get-Item $exePath).VersionInfo.ProductVersion
Check ("exe-version (" + $ver + ")") ($ver -like ("$Version+*"))

$driftA = [DateTime]::UtcNow.AddDays(-30)
$driftB = [DateTime]::UtcNow.AddDays(-3)
$data = ('x' * 8192)
Set-Content -Path (Join-Path $a 'same.bin') -Value $data -NoNewline -Encoding ASCII
Set-Content -Path (Join-Path $b 'same.bin') -Value $data -NoNewline -Encoding ASCII
Set-Content -Path (Join-Path $aslow 'grow.bin') -Value ('g' * 4194304) -NoNewline -Encoding ASCII
Set-ItemProperty (Join-Path $a 'same.bin') -Name LastWriteTimeUtc -Value $driftA
Set-ItemProperty (Join-Path $b 'same.bin') -Name LastWriteTimeUtc -Value $driftB

$tasks = @{
  Tasks = @(
    @{ Name='t-main'; Mode='ToRemote'; LocalPath=$a; RemotePath=$b; Enabled=$true;
       DebounceMs=500; PollIntervalSec=3 },
    @{ Name='t-slow'; Mode='ToRemote'; LocalPath=$aslow; RemotePath=$bslow; Enabled=$true;
       DebounceMs=500; PollIntervalSec=3600; SpeedLimitKBps=256 },
    @{ Name='t-live'; Mode='ToRemote'; LocalPath=$alive; RemotePath=$blive; Enabled=$true;
       DebounceMs=1000; PollIntervalSec=3600 },
    @{ Name='t-bidi'; Mode='Bidirectional'; LocalPath=$a2; RemotePath=$b2; Enabled=$true;
       DebounceMs=500; PollIntervalSec=3 },
    @{ Name='t-local'; Mode='ToLocal'; LocalPath=$a3; RemotePath=$b3; Enabled=$true;
       DebounceMs=500; PollIntervalSec=3 },
    @{ Name='t-hist'; Mode='ToRemote'; LocalPath=$a4; RemotePath=$b4; Enabled=$true;
       DebounceMs=500; PollIntervalSec=3 },
    @{ Name='t-inc'; Mode='ToRemote'; LocalPath=$a5; RemotePath=$b5; Enabled=$true;
       DebounceMs=400; PollIntervalSec=3600; IncrementalSync=$true },  # 纯事件驱动：轮询不掺入，事件通道才是增量
    @{ Name='t-inc2'; Mode='Bidirectional'; LocalPath=$a6; RemotePath=$b6; Enabled=$true;
       DebounceMs=400; PollIntervalSec=3600; IncrementalSync=$true }   # v2.0.1：双向增量（单侧子目录变动场景）
  )
}

# pre-seeded first-sync conflict pair: same name, different content+size, mtimes hours apart
Set-Content -Path (Join-Path $a2 'doc.txt') -Value 'local-newer' -NoNewline -Encoding ASCII
Set-Content -Path (Join-Path $b2 'doc.txt') -Value 'remote-older-x' -NoNewline -Encoding ASCII
Set-ItemProperty (Join-Path $a2 'doc.txt') -Name LastWriteTimeUtc -Value ([DateTime]::UtcNow)
Set-ItemProperty (Join-Path $b2 'doc.txt') -Name LastWriteTimeUtc -Value ([DateTime]::UtcNow.AddHours(-3))

# v2.0.0 S2-a archive-block: a FILE occupies the task's history dir, so every archive fails.
# With history enabled the engine must refuse to overwrite (old version kept) until unblocked.
# (Set-Content does NOT create parent dirs - state\history may not exist yet: create it first.)
New-Item -ItemType Directory -Path (Join-Path $homeDir 'state\history') -Force | Out-Null
Set-Content -Path (Join-Path $homeDir 'state\history\t-hist') -Value 'blocker' -NoNewline -Encoding ASCII

$tasksJson = ConvertTo-Json $tasks -Depth 5
$null = ConvertFrom-Json $tasksJson
Set-Content -Path (Join-Path $homeDir 'tasks.json') -Value $tasksJson -Encoding UTF8

$env:DATASYS_HOME = $homeDir
$script:proc = Start-Process -FilePath $exePath -ArgumentList '--tray' -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 3
if ($script:proc.HasExited) { Write-Host 'FAIL app-exited-immediately'; Release-All; exit 1 }
Write-Host 'app started (tray)'

try {
  # ---------- 0. log visibility ----------
  Check 'log-file-created' (WaitUntil { (Get-ChildItem (Join-Path $homeDir 'logs') -Filter 'sync-*.log' -ErrorAction SilentlyContinue).Count -gt 0 } 15)
  Check 'log-readable-utf8' (WaitUntil { ((Get-LogLines) -join "`n") -match '任务启动' } 15)

  # ---------- 1. first sync basics + P1-4 content compare ----------
  Set-Content -Path (Join-Path $a 'base1.txt') -Value 'base-one' -Encoding ASCII
  Set-Content -Path (Join-Path $a 'base2.txt') -Value 'base-two' -Encoding ASCII
  Check 'first-sync-copies-base1' (WaitUntil { Test-Path (Join-Path $b 'base1.txt') } 30)
  Check 'first-sync-copies-base2' (WaitUntil { Test-Path (Join-Path $b 'base2.txt') } 15)
  Check 'first-sync-drifted-same-content-no-conflict-copy' `
    (((Get-ChildItem $b -Recurse -Filter '*.conflict-*' -ErrorAction SilentlyContinue).Count -eq 0) -and
     (Test-Path (Join-Path $b 'same.bin')))
  $bMtime = (Get-Item (Join-Path $b 'same.bin')).LastWriteTimeUtc
  # the base1 copy round re-adjudicates B's drifted twin at its start: hash equal ->
  # baseline mtime written back (heal). Seeing base1 means the heal already ran.
  Check 'drifted-same-content-healed-to-baseline-mtime' ($bMtime -eq $driftA)

  Rename-Item -Path (Join-Path $a 'base1.txt') -NewName 'renamed1.txt'
  Check 'rename-follows' (WaitUntil { Test-Path (Join-Path $b 'renamed1.txt') } 20)
  Remove-Item -Path (Join-Path $a 'base2.txt') -Force
  Check 'delete-propagates' (WaitUntil { -not (Test-Path (Join-Path $b 'base2.txt')) } 20)

  # ---------- 2. P0-4 fuse recheck: 18 denied siblings must not block the rest ----------
  $acct = "$env:USERDOMAIN\$env:USERNAME"
  for ($i = 0; $i -lt 18; $i++) {
    $d = Join-Path $a ("denied{0:d2}" -f $i)
    New-Item -ItemType Directory -Path $d -Force | Out-Null
    Set-Content -Path (Join-Path $d 'inner.txt') -Value ('d' + $i) -Encoding ASCII
    $null = & icacls.exe $d /deny "${acct}:(OI)(CI)F"
    if ($LASTEXITCODE -eq 0) { $script:deniedDirs += $d }
  }
  Check 'acl-deny-applied-to-18-dirs' ($script:deniedDirs.Count -eq 18)
  Set-Content -Path (Join-Path $a 'keeper.txt') -Value 'keep-me' -Encoding ASCII
  Check 'fuse-recheck-keeper-syncs-despite-18-denied-dirs' (WaitUntil { Test-Path (Join-Path $b 'keeper.txt') } 30)
  Check 'scan-errors-reported' (WaitUntil { ((Get-LogLines) -join "`n") -match '个目录读不了' } 15)
  foreach ($d in $script:deniedDirs) {
    $null = & icacls.exe $d /remove:d $acct
  }
  $script:deniedDirs = @()
  Check 'recovered-dirs-backfill' (WaitUntil { (Test-Path (Join-Path $b 'denied00\inner.txt')) -and (Test-Path (Join-Path $b 'denied17\inner.txt')) } 120)

  # ---------- 3. P1-3 hash-unreadable path: protected, no action failures ----------
  # t-main (poll 3s): passes run every ~3s regardless of watcher health - fully poll-driven.
  Set-Content -Path (Join-Path $a 'hash.txt') -Value 'v1-aaaa' -Encoding ASCII
  Check 'hash-baseline-round' (WaitUntil { (Get-Content (Join-Path $b 'hash.txt') -ErrorAction SilentlyContinue) -eq 'v1-aaaa' } 20)
  $hp = Join-Path $a 'hash.txt'
  Start-Lock $hp 'None' 60
  Set-Content -Path $hp -Value 'v2-bbbb' -Encoding ASCII   # same length
  # mtime must sit OUTSIDE the 2s diff tolerance vs the baseline entry, otherwise the
  # same-length change is invisible by design (known boundary, forced-full-verify deferred)
  Set-ItemProperty $hp -Name LastWriteTimeUtc -Value ([DateTime]::UtcNow.AddMinutes(-5))
  Check 'hash-lock-confirmed' (Wait-LockConfirmed $hp)
  Start-Sleep -Seconds 6
  Check 'hash-unreadable-target-untouched' ((Get-Content (Join-Path $b 'hash.txt') -ErrorAction SilentlyContinue) -eq 'v1-aaaa')
  Check 'hash-unreadable-no-action-failures' ((Log-FailureWarnCount) -eq 0)
  Check 'hash-unreadable-logged' (WaitUntil { ((Get-LogLines) -join "`n") -match '暂时读不了' } 10)
  Release-All
  Check 'hash-unlocked' (Wait-Unlocked $hp)
  # adaptive polling stretches the reconciliation interval to its 300s floor once both
  # watchers are proven alive - recovery must be event-driven, not poll-driven
  Set-Content -Path (Join-Path $a 'kick.txt') -Value 'k' -Encoding ASCII
  Check 'hash-recovered-after-unlock' (WaitUntil { (Get-Content (Join-Path $b 'hash.txt') -ErrorAction SilentlyContinue) -eq 'v2-bbbb' } 20)

  # ---------- 4. P0-3 targeted retry + storm fix + preflight zero-archive ----------
  # on t-live (poll 3600s): the ONLY retry driver is the backoff timer, so every
  # subsequent failure round is a targeted pass (pure-retry trigger). Lock held 90s.
  Set-Content -Path (Join-Path $alive 'retry.txt') -Value 'r1' -Encoding ASCII
  Check 'retry-baseline-round' (WaitUntil { (Get-Content (Join-Path $blive 'retry.txt') -ErrorAction SilentlyContinue) -eq 'r1' } 20)
  $rp = Join-Path $blive 'retry.txt'   # lock the DESTINATION side: engine's rename-overwrite must fail
  Start-Lock $rp 'Read' 90
  Check 'retry-lock-confirmed' (Wait-LockConfirmed $rp)
  Set-Content -Path (Join-Path $alive 'retry.txt') -Value 'r2-updated' -Encoding ASCII
  Check 'first-failure-enters-retry' (WaitUntil { (Log-FailureWarnCount) -ge 1 } 20)
  $c1 = Log-FailureWarnCount
  Start-Sleep -Seconds 3
  $c2 = Log-FailureWarnCount
  Check 'storm-suppressed-failure-rate' (($c2 - $c1) -le 1)   # old bug: ~6 warn/3s at 500ms cadence
  $histLive = Join-Path $homeDir 'state\history\t-live'
  $midArch = (Get-ChildItem $histLive -Recurse -File -ErrorAction SilentlyContinue).Count
  Check 'preflight-zero-archives-while-locked' ($midArch -eq 0)
  Release-All
  Check 'retry-unlocked' (Wait-Unlocked $rp)
  # no kick: the backoff timer alone must drive the targeted pass to success
  Check 'targeted-retry-completes' (WaitUntil { (Get-Content (Join-Path $blive 'retry.txt') -ErrorAction SilentlyContinue) -eq 'r2-updated' } 60)
  Check 'targeted-retry-logged' (WaitUntil { ((Get-LogLines) -join "`n") -match '定点重试' } 15)
  $postArch = (Get-ChildItem $histLive -Recurse -File -ErrorAction SilentlyContinue).Count
  Check 'history-exactly-one-archive-after-success' ($postArch -eq 1)

  # ---------- 5. P1-1 debounce max-wait: continuous writes sync without polling ----------
  for ($i = 0; $i -lt 40; $i++) {
    Set-Content -Path (Join-Path $alive ("live-{0:d2}.txt" -f $i)) -Value ('L' + $i) -Encoding ASCII
    Start-Sleep -Milliseconds 300
  }
  Check 'debounce-maxwait-syncs-during-continuous-writes' `
    (WaitUntil { Test-Path (Join-Path $blive 'live-39.txt') } 60)

  # ---------- 6. P0-1+P0-2 stability guard: writer grows the file during speed-limited copy ----------
  Check 'slow-baseline-synced' (WaitUntil { (Get-Item (Join-Path $bslow 'grow.bin') -ErrorAction SilentlyContinue).Length -eq 4194304 } 90)
  $gp = Join-Path $aslow 'grow.bin'
  $c0 = Log-FailureWarnCount   # section-local failure baseline (earlier scenarios logged failures too)
  $ok1 = Append-WithRetry $gp (New-Object byte[] 4194304)   # -> 8MB, copy starts (32s @256KB/s)
  Check 'append1-landed' $ok1
  # writer process: appends 16 x 64KB, first at once then every 2.5s (~40s total) -> 9MB.
  # opened with share Read BEFORE the engine joins, so the engine can keep reading mid-write.
  $env:DSWRPATH = $gp
  $wcmd = '$f=[System.IO.File]::Open($env:DSWRPATH,''Append'',''Write'',''Read''); 1..16 | ForEach-Object { $b=New-Object byte[] 65536; $f.Write($b,0,$b.Length); $f.Flush(); Start-Sleep -Milliseconds 2500 }; $f.Dispose()'
  $writer = Start-Process powershell -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile','-Command', $wcmd
  $script:helpers += $writer
  Check 'guard-failure-enters-retry' (WaitUntil { (Log-FailureWarnCount) -ge ($c0 + 1) } 90)
  Check 'guard-target-kept-old-while-source-grew' `
    (WaitUntil { ((Get-Item (Join-Path $bslow 'grow.bin')).Length -eq 4194304) -and
                  ((Get-Item (Join-Path $aslow 'grow.bin')).Length -gt 8388608) } 30)
  $histSlow = Join-Path $homeDir 'state\history\t-slow'
  $midSlow = (Get-ChildItem $histSlow -Recurse -File -ErrorAction SilentlyContinue).Count
  Check 'guard-abort-rounds-archive-nothing' ($midSlow -eq 0)
  Check 'stable-round-completes' (WaitUntil { (Get-Item (Join-Path $bslow 'grow.bin')).Length -eq 9437184 } 300)
  Check 'history-exactly-one-archive-of-old-version' `
    ((Get-ChildItem $histSlow -Recurse -File -ErrorAction SilentlyContinue).Count -eq 1)

  # ---------- 7. v1.8.1 P0: folder deletion preserves non-synced content ----------
  # v1.8.0 bug: engine deleted the whole target folder recursively - target-side self-created
  # files (and conflict copies) vanished and never entered history. Now known children are
  # deleted individually and the folder is kept when leftovers remain.
  New-Item -ItemType Directory -Path (Join-Path $a 'keepdir') -Force | Out-Null
  Set-Content -Path (Join-Path $a 'keepdir\synced.txt') -Value 's' -Encoding ASCII
  Check 'keepdir-baseline-landed' (WaitUntil { Test-Path (Join-Path $b 'keepdir\synced.txt') } 30)
  Set-Content -Path (Join-Path $b 'keepdir\remote-only.txt') -Value 'r' -Encoding ASCII
  Start-Sleep -Seconds 3   # let the target-side create settle (it must not be synced away)
  Remove-Item -Path (Join-Path $a 'keepdir') -Recurse -Force   # source deletes the WHOLE folder
  Check 'folder-delete-removes-synced-child' (WaitUntil { -not (Test-Path (Join-Path $b 'keepdir\synced.txt')) } 30)
  Check 'folder-delete-keeps-remote-only-file' (WaitUntil { Test-Path (Join-Path $b 'keepdir\remote-only.txt') } 20)
  Check 'folder-delete-keeps-folder' (Test-Path (Join-Path $b 'keepdir'))

  # ---------- 8. bidirectional live sync (two-way propagation) ----------
  New-Item -ItemType Directory -Path (Join-Path $a2 'two') -Force | Out-Null
  Set-Content -Path (Join-Path $a2 'two\a.txt') -Value 'from-local' -Encoding ASCII
  Check 'bidi-local-to-remote' (WaitUntil { Test-Path (Join-Path $b2 'two\a.txt') } 30)
  Set-Content -Path (Join-Path $b2 'two\b.txt') -Value 'from-remote' -Encoding ASCII
  Check 'bidi-remote-to-local' (WaitUntil { Test-Path (Join-Path $a2 'two\b.txt') } 30)

  # ---------- 9. first-sync conflict: newer side wins, loser keeps a conflict copy ----------
  Check 'conflict-winner-content-propagated' (WaitUntil { (Get-Content (Join-Path $b2 'doc.txt') -ErrorAction SilentlyContinue) -eq 'local-newer' } 30)
  Check 'conflict-loser-copy-kept' (WaitUntil { (Get-ChildItem $b2 -Filter 'doc.conflict-*.txt').Count -eq 1 } 30)
  Check 'conflict-winner-side-untouched' ((Get-Content (Join-Path $a2 'doc.txt') -ErrorAction SilentlyContinue) -eq 'local-newer')

  # ---------- 10. ToLocal one-way: remote lands local, local self-created untouched, remote delete propagates ----------
  Set-Content -Path (Join-Path $b3 'cloud.txt') -Value 'cloud-data' -Encoding ASCII
  Check 'tolocal-remote-new-file-lands' (WaitUntil { (Get-Content (Join-Path $a3 'cloud.txt') -ErrorAction SilentlyContinue) -eq 'cloud-data' } 30)
  Set-Content -Path (Join-Path $a3 'draft.txt') -Value 'local-only' -Encoding ASCII
  Start-Sleep -Seconds 3
  Check 'tolocal-self-created-kept-locally' (Test-Path (Join-Path $a3 'draft.txt'))
  Check 'tolocal-self-created-not-synced' (-not (Test-Path (Join-Path $b3 'draft.txt')))
  Remove-Item -Path (Join-Path $b3 'cloud.txt') -Force
  Check 'tolocal-remote-delete-propagates' (WaitUntil { -not (Test-Path (Join-Path $a3 'cloud.txt')) } 30)

  # ---------- 12. v2.0.0 S2-a: archive failure blocks overwrite, resolves after unblock ----------
  Set-Content -Path (Join-Path $a4 'doc.txt') -Value 'hb-v1' -NoNewline -Encoding ASCII
  Check 'histblock-baseline-synced' (WaitUntil { (Get-Content (Join-Path $b4 'doc.txt') -ErrorAction SilentlyContinue) -eq 'hb-v1' } 30)
  $hbC0 = Log-FailureWarnCount   # section-local failure baseline
  Set-Content -Path (Join-Path $a4 'doc.txt') -Value 'hb-v2-longer' -NoNewline -Encoding ASCII   # overwrite needs the old version archived first
  Start-Sleep -Seconds 8   # 几轮重试窗口：阻断期间目标必须保持旧版
  Check 'histblock-target-kept-old' ((Get-Content (Join-Path $b4 'doc.txt') -ErrorAction SilentlyContinue) -eq 'hb-v1')
  Check 'histblock-logged' (WaitUntil { ((Get-LogLines) -join "`n") -match '历史存档失败' } 15)
  Check 'histblock-failure-entered-retry' ((Log-FailureWarnCount) -ge ($hbC0 + 1))
  Remove-Item -Path (Join-Path $homeDir 'state\history\t-hist') -Force -ErrorAction SilentlyContinue   # unblock: backoff retry must complete the overwrite
  Check 'histblock-resolved-after-unblock' (WaitUntil { (Get-Content (Join-Path $b4 'doc.txt') -ErrorAction SilentlyContinue) -eq 'hb-v2-longer' } 40)

  # ---------- 13. v2.0.0 S3: incremental scan note lands in the engine log ----------
  Set-Content -Path (Join-Path $a5 'inc-base.txt') -Value 'inc1' -NoNewline -Encoding ASCII
  Check 'incr-baseline-synced' (WaitUntil { (Get-Content (Join-Path $b5 'inc-base.txt') -ErrorAction SilentlyContinue) -eq 'inc1' } 30)
  Set-Content -Path (Join-Path $a5 'inc-new.txt') -Value 'inc2' -NoNewline -Encoding ASCII   # event-triggered pass -> incremental
  Check 'incr-note-in-log' (WaitUntil { ((Get-LogLines) -join "`n") -match '任务 t-inc：增量：重扫' } 30)
  Check 'incr-new-synced' (WaitUntil { (Get-Content (Join-Path $b5 'inc-new.txt') -ErrorAction SilentlyContinue) -eq 'inc2' } 20)

  # ---------- 13b. v2.0.1: a one-sided SUBFOLDER change syncs only the changed file (one-way) ----------
  # v2.0.0 P0: the incremental pass compared just the changed side's folder against a baseline cut
  # down to that same folder, so the unchanged siblings looked "missing on the other side" and the
  # whole folder was copied again (each overwrite archived). Only root-level changes were smoked before.
  $sub5 = Join-Path $a5 'sub'
  New-Item -ItemType Directory -Path $sub5 -Force | Out-Null
  foreach ($n in 's1','s2','s3') { Set-Content -Path (Join-Path $sub5 ($n + '.txt')) -Value $n -NoNewline -Encoding ASCII }
  Check 'incr-subfolder-synced' (WaitUntil { ((Test-Path (Join-Path $b5 'sub\s1.txt')) -and (Test-Path (Join-Path $b5 'sub\s3.txt'))) } 30)
  Start-Sleep -Seconds 2   # let that pass finish and its log line land
  $incA0  = Incr-NoteCount 't-inc'
  $histA0 = Hist-Count 't-inc'
  Set-Content -Path (Join-Path $sub5 's1.txt') -Value 's1-edited-longer' -NoNewline -Encoding ASCII
  Check 'incr-subfolder-edit-synced' (WaitUntil { (Get-Content (Join-Path $b5 'sub\s1.txt') -ErrorAction SilentlyContinue) -eq 's1-edited-longer' } 30)
  Check 'incr-subfolder-pass-was-incremental' (WaitUntil { (Incr-NoteCount 't-inc') -gt $incA0 } 15)
  Start-Sleep -Seconds 3   # a whole-folder re-copy would show up as extra archives
  Check 'incr-subfolder-only-changed-file-archived' ((Hist-Count 't-inc') -eq ($histA0 + 1))
  Check 'incr-subfolder-siblings-intact' `
    (((Get-Content (Join-Path $b5 'sub\s2.txt') -ErrorAction SilentlyContinue) -eq 's2') -and
     ((Get-Content (Join-Path $b5 'sub\s3.txt') -ErrorAction SilentlyContinue) -eq 's3') -and
     (Test-Path (Join-Path $a5 'sub\s2.txt')) -and (Test-Path (Join-Path $a5 'sub\s3.txt')))

  # ---------- 13c. v2.0.1: same shape in BIDIRECTIONAL mode ----------
  # The v2.0.0 defect deleted the unchanged siblings on the changed side here.
  $sub6 = Join-Path $a6 'sub'
  New-Item -ItemType Directory -Path $sub6 -Force | Out-Null
  foreach ($n in 'd1','d2','d3') { Set-Content -Path (Join-Path $sub6 ($n + '.txt')) -Value $n -NoNewline -Encoding ASCII }
  Check 'incr-bidi-subfolder-synced' (WaitUntil { ((Test-Path (Join-Path $b6 'sub\d1.txt')) -and (Test-Path (Join-Path $b6 'sub\d3.txt'))) } 30)
  Start-Sleep -Seconds 2
  $incB0 = Incr-NoteCount 't-inc2'
  Set-Content -Path (Join-Path $sub6 'd1.txt') -Value 'd1-edited-longer' -NoNewline -Encoding ASCII
  Check 'incr-bidi-subfolder-edit-synced' (WaitUntil { (Get-Content (Join-Path $b6 'sub\d1.txt') -ErrorAction SilentlyContinue) -eq 'd1-edited-longer' } 30)
  Check 'incr-bidi-pass-was-incremental' (WaitUntil { (Incr-NoteCount 't-inc2') -gt $incB0 } 15)
  Start-Sleep -Seconds 3
  Check 'incr-bidi-sibling-kept-local' `
    (((Get-Content (Join-Path $a6 'sub\d2.txt') -ErrorAction SilentlyContinue) -eq 'd2') -and
     ((Get-Content (Join-Path $a6 'sub\d3.txt') -ErrorAction SilentlyContinue) -eq 'd3'))
  Check 'incr-bidi-sibling-kept-remote' `
    (((Get-Content (Join-Path $b6 'sub\d2.txt') -ErrorAction SilentlyContinue) -eq 'd2') -and
     ((Get-Content (Join-Path $b6 'sub\d3.txt') -ErrorAction SilentlyContinue) -eq 'd3'))
  Check 'incr-bidi-only-changed-file-archived' ((Hist-Count 't-inc2') -eq 1)

  # ---------- 14. global cleanliness ----------
  Start-Sleep -Seconds 5
  Check 'no-conflict-copies-anywhere' ((Get-ChildItem @($b,$bslow,$blive) -Recurse -Filter '*.conflict-*' -ErrorAction SilentlyContinue).Count -eq 0)
  Check 'no-tmp-residue-anywhere' ((Get-ChildItem @($b,$bslow,$blive) -Recurse -Filter '*.datasync-tmp' -ErrorAction SilentlyContinue).Count -eq 0)
  $errs = (Get-LogLines) | Where-Object { $_ -match '\[ERROR\]' }
  Check 'log-has-no-error-lines' ($errs.Count -eq 0)
}
finally {
  Stop-App
  Release-All
  Start-Sleep -Seconds 1
  Stop-App
  if ($script:failed -gt 0) {
    Dump-Diagnostics
    Write-Host ("sandbox-kept: " + $root)
  } else {
    try { Remove-Item -Path $root -Recurse -Force -ErrorAction SilentlyContinue } catch {}
  }
}

Write-Host ("RESULT: " + $(if ($script:failed -eq 0) { 'ALL PASS' } else { ("FAILED " + $script:failed) }))
exit $(if ($script:failed -eq 0) { 0 } else { 1 })
