<#
.SYNOPSIS
  Gitberth's regression run on this PC: the tests with coverage, then a report another Claude instance can act on.
  No AI is involved while it runs.

.DESCRIPTION
  It copies this tree into the WSL distro's own filesystem (Ubuntu; only what changed since the last run), runs
  tests/regression/regression.sh there against Docker Desktop (the unit tests, the end-to-end scenarios in their rigs,
  coverage on both), runs each failed scenario once more alone to tell flaky from real, and writes the report:

    ~/gitberth-reports/<yyyy-MM-dd_HHmm>/ in the distro (and a "latest" link), which Windows reaches as
    \\wsl.localhost\<distro>\home\<user>\gitberth-reports\<stamp>\:
      report.md     everything: results, every failure with its error and Gitberth's log, coverage by kind, area and
                    file, every uncovered line with its code, the known unreachable lines apart, the comparison with
                    the previous run, and how to add tests. Hand it to Claude.
      summary.md    one screen of it
      index.html    the line-by-line coverage report (ReportGenerator)
      raw\          the inputs: each suite's results, the coverage files, the logs

  The rigs are taken down at the end (-Keep leaves them up). Reports stay private: they're never committed.
  Requires Docker Desktop with WSL integration on for the distro, and rsync and python3 in the distro.

.PARAMETER Quick
  The unit tests with coverage, nothing else (a few minutes).
.PARAMETER Groups
  Those end-to-end groups, e.g. "00 25" (and the unit tests, unless -NoUnit). Without -Groups or -Quick: every group.
.PARAMETER NoUnit
  Leave out the unit tests.
.PARAMETER Templates
  Add the template smoke (every template; it pulls their images, many GB the first time).
.PARAMETER TemplateList
  The template smoke for these templates only, e.g. "memos,miniflux".
.PARAMETER Lanes
  Rigs side by side, 1 to 3. Default: what fits the Docker host (3 with 12 CPUs and 24 GB, else 2).
.PARAMETER Target
  local (Docker Desktop, the default) or user@host: a Linux Docker host over SSH (this PC's ssh, keys and agent), as
  tests/e2e/remote.ps1 does. The report is still made here.
.PARAMETER Key
  An SSH private key for -Target.
.PARAMETER Out
  A copy of the report's folder in this folder too (e.g. on Windows).
.PARAMETER Keep
  Leave the rigs up (and the images the run pulled), for a faster next run or to look around.
.PARAMETER NoRerun
  Don't run failed scenarios again.
.PARAMETER NoOpen
  Don't open report.md at the end.
.PARAMETER Down
  Take every rig down (a, b and c), and nothing else.
.PARAMETER Distro
  The WSL distro (Ubuntu).

.EXAMPLE
  tests\regression\Run-Regression.cmd
  Everything: the unit tests and every scenario group, with coverage. About an hour.
.EXAMPLE
  tests\regression\Run-Regression.cmd -Quick
  The unit tests with coverage: a few minutes.
.EXAMPLE
  tests\regression\Run-Regression.cmd -Groups "00 25" -Lanes 2
  Two scenario groups and the unit tests, with coverage.
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [switch] $Quick,
    [string] $Groups = '',
    [switch] $NoUnit,
    [switch] $Templates,
    [string] $TemplateList = '',
    [ValidateRange(0, 3)] [int] $Lanes = 0,
    [string] $Target = 'local',
    [string] $Key = '',
    [string] $Out = '',
    [switch] $Keep,
    [switch] $NoRerun,
    [switch] $NoOpen,
    [switch] $Down,
    [string] $Distro = 'Ubuntu'
)
# Native commands' exit codes are checked one by one (Windows PowerShell turns their stderr into errors otherwise).
$ErrorActionPreference = 'Continue'
# The run's output is UTF-8 (a preview's name, Gitberth's log). This file stays ASCII: Windows PowerShell reads a
# script without a byte-order mark in the system's code page.
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
$started = Get-Date

function Say([string] $text) { Write-Host "[regression] $text" }
function Fail([string] $text) { Write-Host "[regression] $text" -ForegroundColor Red; exit 2 }

$tree = (Resolve-Path (Join-Path $PSScriptRoot '..\..') -ErrorAction Stop).Path
if (-not (Test-Path (Join-Path $tree 'tests\regression\regression.sh'))) { Fail "No tests\regression\regression.sh under $tree" }
if (-not (Get-Command wsl.exe -ErrorAction SilentlyContinue)) {
    Fail 'wsl.exe is missing: install WSL and the Ubuntu distro, and turn on Docker Desktop''s WSL integration for it.'
}

# The distro, and where its home is for Windows (\\wsl.localhost\<distro>\home\<user>).
& wsl.exe -d $Distro --exec true 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { Fail "The WSL distro $Distro isn't there (wsl -l -v lists them); -Distro names another." }
$linuxHome = (& wsl.exe -d $Distro --exec sh -c 'echo $HOME' | Out-String).Trim()
$winHome = (& wsl.exe -d $Distro --exec wslpath -w $linuxHome | Out-String).Trim()
$linuxTree = (& wsl.exe -d $Distro --exec wslpath -a -u $tree | Out-String).Trim()
if (-not $linuxHome -or -not $winHome -or -not $linuxTree) { Fail "Couldn't read the distro's home or this tree's path in it." }
$state = Join-Path $winHome 'gitberth-regression'
if (-not (Test-Path $state)) { New-Item -ItemType Directory -Path $state -ErrorAction Stop | Out-Null }

# regression.sh's options.
$opts = @()
if ($Down) { $opts += '--down' }
if ($Quick) { $opts += '--quick' }
if ($Groups) { $opts += '--groups'; $opts += ($Groups -replace ',', ' ').Trim() }
if ($NoUnit) { $opts += '--no-unit' }
if ($TemplateList) { $opts += '--templates'; $opts += $TemplateList } elseif ($Templates) { $opts += '--templates' }
if ($Lanes -gt 0) { $opts += '--lanes'; $opts += "$Lanes" }
if ($Keep) { $opts += '--keep' }
if ($NoRerun) { $opts += '--no-rerun' }
if ($Target -and $Target -ne 'local') {
    if ($Target -notmatch '^[^@\s]+@[^@\s]+$') { Fail "-Target is local or user@host, not $Target" }
    $ssh = (Get-Command ssh.exe -ErrorAction SilentlyContinue).Source
    if (-not $ssh) { Fail 'ssh.exe is missing (Windows OpenSSH client).' }
    $opts += '--target'; $opts += $Target
    $opts += '--ssh'; $opts += (& wsl.exe -d $Distro --exec wslpath -a -u $ssh | Out-String).Trim()
    if ($Key) { $opts += '--key'; $opts += (Resolve-Path $Key -ErrorAction Stop).Path }
}

# What the report says about the tree and the command; through WSLENV, untouched.
$command = 'Run-Regression' + (($PSBoundParameters.GetEnumerator() | ForEach-Object {
    if ($_.Value -is [switch]) { if ($_.Value) { " -$($_.Key)" } } else { " -$($_.Key) '$($_.Value)'" } }) -join '')
$env:GBR_SOURCE = $tree
$env:GBR_COMMAND = $command
$env:GBR_COMMIT = ''
if ((Test-Path (Join-Path $tree '.git')) -and (Get-Command git.exe -ErrorAction SilentlyContinue)) {
    $sha = (& git.exe -C $tree rev-parse --short HEAD 2>$null | Out-String).Trim()
    $branch = (& git.exe -C $tree rev-parse --abbrev-ref HEAD 2>$null | Out-String).Trim()
    $dirty = @(& git.exe -C $tree status --porcelain 2>$null).Count
    if ($sha) { $env:GBR_COMMIT = "$branch $sha" + $(if ($dirty) { " (+$dirty changed files)" } else { '' }) }
}
$names = @('GBR_SOURCE', 'GBR_COMMAND', 'GBR_COMMIT')
$env:WSLENV = (@($env:WSLENV -split ':' | Where-Object { $_ -and ($names -notcontains ($_ -replace '/.*$', '')) }) + $names) -join ':'

# The sync step goes into the distro as a file (Unix line endings), and runs from there; it runs the rest.
$sync = [IO.File]::ReadAllText((Join-Path $tree 'tests\regression\sync.sh')).Replace("`r`n", "`n")
[IO.File]::WriteAllText((Join-Path $state 'sync.sh'), $sync, (New-Object Text.UTF8Encoding $false))
$lastRun = Join-Path $state 'last-run'
$before = if (Test-Path $lastRun) { (Get-Content $lastRun -Raw).Trim() } else { '' }

Say "tree: $tree"
Say "in ${Distro}: $linuxHome/gitberth-regression (tree copy, caches); reports in $linuxHome/gitberth-reports"
& wsl.exe -d $Distro --exec sh "$linuxHome/gitberth-regression/sync.sh" $linuxTree @opts
$rc = $LASTEXITCODE
if ($Down) { exit $rc }

$run = if (Test-Path $lastRun) { (Get-Content $lastRun -Raw).Trim() } else { '' }
if (-not $run -or $run -eq $before) {
    Say ("no report: the run didn't start (exit code {0})" -f $rc)
    exit $(if ($rc -ne 0) { $rc } else { 2 })
}
$winRun = (& wsl.exe -d $Distro --exec wslpath -w $run | Out-String).Trim()
$report = Join-Path $winRun 'report.md'
if ($Out) {
    $dest = Join-Path $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Out) (Split-Path $winRun -Leaf)
    Say "copying the report's folder to $dest"
    & robocopy.exe $winRun $dest /E /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { Say "copying it to $dest failed (robocopy exit code $LASTEXITCODE)" }
}
Say ("done in {0:N1} min, exit code {1}" -f ((Get-Date) - $started).TotalMinutes, $rc)
if (Test-Path $report) {
    Say "the report: $report"
    Say "line by line: $(Join-Path $winRun 'index.html')"
    if (-not $NoOpen) {
        # The app .md files open with, else Notepad.
        $assoc = (& cmd.exe /c assoc .md 2>&1 | Out-String).Trim()
        if ($assoc -match '^\.md=') { Invoke-Item $report } else { Start-Process notepad.exe -ArgumentList "`"$report`"" }
    }
} else {
    Say "no report.md in $winRun (see raw\logs\console.log there)"
}
exit $rc
