<#
.SYNOPSIS
  Gitberth's regression run on this PC: the tests with coverage, then a report another Claude instance can act on.
  No AI is involved while it runs.

.DESCRIPTION
  It copies this tree into the WSL distro's own filesystem (Ubuntu; only what changed since the last run), runs
  tests/regression/regression.sh there against Docker Desktop, with coverage, and by default every test the repo has:

    the unit tests (tests/Gitberth.Tests), beside the rigs' start
    every end-to-end scenario group (tests/e2e/scenarios), split over the rigs (lanes)
    the template smoke: every template installed, deployed, answering and deleted, with production timings, in shares
    the UI tests (tests/Gitberth.UiTests, Playwright for .NET) against a rig set up for them
    the docs' screenshots as tests (tests/e2e/shots; the pictures aren't kept)
    the end-to-end tooling's own tests (tests/e2e/impact_test.py, tests/e2e/shots/stale_test.py)

  The scenario groups go first; then each rig takes the next of the rest as it's free. Each failed test (not a unit or
  tooling test) runs once more alone, to tell flaky from real. The rigs pull Docker Hub's images through its mirror
  (mirror.gcr.io), so a whole run stays within Docker Hub's anonymous limit. Then the report:

    ~/gitberth-reports/<yyyy-MM-dd_HHmm>/ in the distro (and a "latest" link), which Windows reaches as
    \\wsl.localhost\<distro>\home\<user>\gitberth-reports\<stamp>\:
      report.md     everything: results, every failure with its error and Gitberth's log, coverage by kind, area and
                    file, every uncovered line with its code, the known unreachable lines apart, the comparison with
                    the previous run, and how to add tests. Hand it to Claude.
      summary.md    one screen of it
      index.html    the line-by-line coverage report (ReportGenerator)
      raw\          the inputs: each suite's results, the coverage files, the logs

  The rigs are taken down at the end (-Keep leaves them up). Reports stay private: they're never committed. A full
  run's summary numbers alone go on the stats page (README.md, "The stats page"), unless -NoPublish.
  Requires Docker Desktop with WSL integration on for the distro, and rsync and python3 in the distro.

  Then the space the run used goes back to Windows (README.md, "Disk space"), unless -Keep: what the run left in
  Docker goes but the cache (each rig's images and build cache, and the framework's images, for the next run, within
  -CacheGB; -NoCache gives that back too), the report folders but the newest 5 are deleted (-KeepReports), and both
  virtual disks (the distro's and Docker Desktop's) are trimmed. The window, summary.md and report.md say what was given
  back and what's left: C:'s free space before the run and after the clean-up, each disk's size on disk, the reports,
  the caches and what the cache keeps.
  Once per PC, both disks must be compacted and made sparse, so that from then on a trim gives the space back at once
  (the one-time set-up). Docker Desktop and WSL stop for it (a minute or so; anything open in the distro closes), so a
  run never does it: while it's to do, the run says it's pending. -Clean does it, after asking, when it's safe (no run
  going, no other WSL distro running, nothing in Docker Desktop that isn't the framework's), and starts Docker Desktop
  again before it goes on. -Clean removes everything of the framework's any time.

.PARAMETER Quick
  The unit tests with coverage, nothing else (a few minutes).
.PARAMETER Groups
  Those end-to-end groups only, e.g. "00 25" (and the unit tests, unless -NoUnit; add other suites with -Templates,
  -TemplateList, -Ui, -Shots, -ShotList and -Tooling). Without -Groups or -Quick: everything.
.PARAMETER Skip
  Leave suites out of a run: unit, scenarios, templates, ui, shots, tooling, e.g. -Skip templates,shots.
.PARAMETER NoUnit
  Leave out the unit tests (-Skip unit).
.PARAMETER Templates
  With -Groups: the template smoke too (every template; it pulls their images, many GB, into rigs that go at the end).
  A run without -Groups has it anyway.
.PARAMETER TemplateList
  The template smoke for these templates only, e.g. "memos,miniflux" (with -Groups: added to them).
.PARAMETER Ui
  With -Groups: the UI tests too.
.PARAMETER Shots
  With -Groups: the docs' screenshots too, every picture, as tests.
.PARAMETER ShotList
  The docs' screenshots for these pictures only (with every set-up step), e.g. "dashboard,settings".
.PARAMETER Tooling
  With -Groups: the tooling's own tests too.
.PARAMETER Plan
  Say what the run would do (the suites, the lanes, each lane's groups and the queue after them, the estimate), and
  run nothing.
.PARAMETER Reports
  Where the report folders go, as the distro sees it (default ~/gitberth-reports; a Windows path works too). With
  -Clean: the folder whose old reports go.
.PARAMETER KeepReports
  How many report folders stay, the newest (5): at the end of a run (not with -Keep) and in -Clean the older ones are
  deleted. Never the run's own, never an -Out copy.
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
  Leave the rigs up (and the images the run pulled), for a faster next run or to look around. Nothing is given back
  then: no report folder is deleted, no disk trimmed (the figures are still in the report).
.PARAMETER NoCache
  Keep nothing for the next run: at the end the rigs' engines go whole, and the images this run pulled. By default each
  rig's own engine keeps its images and build cache (its volume, emptied of containers and volumes) and the framework's
  images stay, so the next run pulls and builds only what changed: the cache, within -CacheGB. Images an earlier run
  kept stay with -NoCache; -Clean removes all of it any time.
.PARAMETER CacheGB
  The most the rigs' kept engines may take in all, in GB as Windows counts them (60): each may take a third, and one
  over it goes whole.
.PARAMETER NoRerun
  Don't run failed tests again.
.PARAMETER NoOpen
  Don't open report.md at the end.
.PARAMETER Down
  Take every rig down (a, b and c), and nothing else.
.PARAMETER NoPublish
  Leave the stats page alone. A full run puts its numbers there when it ends (README.md, "The stats page"): a run
  with every suite and nothing left out (no -Quick, -Groups, -Skip, -NoUnit, -TemplateList or -ShotList).
.PARAMETER PublishStats
  Put that finished full run on the stats page again, and nothing else: its folder's name in the reports folder
  (e.g. 2026-12-06_1408), or its path. Takes -Reports and -Distro.
.PARAMETER Clean
  No run: everything the framework keeps in Docker Desktop removed (every rig, and every container, volume, network
  and image of its own: the .NET SDK, docker:29-dind and Playwright's among them), the report folders but the newest
  -KeepReports deleted, and the space given back to Windows. If the one-time set-up hasn't happened yet, or Docker
  Desktop's disk takes 4 GB or more beyond what it holds (its filesystem's records of the files runs made, which only
  a new disk gives back: made when Docker holds nothing at all), it says what it would close and asks first (y/N; not
  asked, and not done, when the window takes no input). Nothing that isn't the framework's is touched. It refuses
  while a run goes (exit code 2). Takes -All, -KeepReports, -Reports and -Distro.
.PARAMETER All
  With -Clean: the caches and the tree's copy go too, and every report folder but the newest: everything the
  framework put on this PC. The next run downloads its NuGet packages again and copies the tree whole.
.PARAMETER Distro
  The WSL distro (Ubuntu).

.EXAMPLE
  tests\regression\Run-Regression.cmd
  Everything, with coverage: about 75 minutes on 3 lanes (estimated from its suites' measured times).
.EXAMPLE
  tests\regression\Run-Regression.cmd -Skip templates,shots
  Everything but the template smoke and the screenshots: about 55 minutes.
.EXAMPLE
  tests\regression\Run-Regression.cmd -Plan
  What a run would do, and how long it would take: nothing runs.
.EXAMPLE
  tests\regression\Run-Regression.cmd -Quick
  The unit tests with coverage: a few minutes.
.EXAMPLE
  tests\regression\Run-Regression.cmd -Groups "00 25" -Lanes 2
  Two scenario groups and the unit tests, with coverage.
.EXAMPLE
  tests\regression\Run-Regression.cmd -Groups "00" -Ui -Tooling -TemplateList "it-tools,memos" -ShotList "dashboard"
  A little of every suite.
.EXAMPLE
  tests\regression\Run-Regression.cmd -PublishStats 2026-12-06_1408
  That finished full run onto the stats page again (after a publish that failed, say).
.EXAMPLE
  tests\regression\Run-Regression.cmd -Clean
  Everything of the framework's in Docker Desktop removed, the old reports deleted, the space given back: a minute
  or two.
.EXAMPLE
  tests\regression\Run-Regression.cmd -Clean -All
  That, and the caches, the tree's copy and every report but the newest.
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [switch] $Quick,
    [string] $Groups = '',
    [string] $Skip = '',
    [switch] $NoUnit,
    [switch] $Templates,
    [string] $TemplateList = '',
    [switch] $Ui,
    [switch] $Shots,
    [string] $ShotList = '',
    [switch] $Tooling,
    [switch] $Plan,
    [string] $Reports = '',
    [ValidateRange(0, 3)] [int] $Lanes = 0,
    [string] $Target = 'local',
    [string] $Key = '',
    [string] $Out = '',
    [switch] $Keep,
    [switch] $NoCache,
    [ValidateRange(1, 1000)] [int] $CacheGB = 60,
    [switch] $NoRerun,
    [switch] $NoOpen,
    [switch] $Down,
    [switch] $NoPublish,
    [string] $PublishStats = '',
    [switch] $Clean,
    [switch] $All,
    [ValidateRange(1, 1000)] [int] $KeepReports = 5,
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
# The disk space: measuring it, giving it back, the one-time set-up, -Clean.
. (Join-Path $PSScriptRoot 'space.ps1')

if ($All -and -not $Clean) { Fail '-All goes with -Clean: Run-Regression.cmd -Clean -All' }
if ($Clean -and ($Quick -or $Groups -or $Skip -or $NoUnit -or $Templates -or $TemplateList -or $Ui -or $Shots -or
        $ShotList -or $Tooling -or $Plan -or $Lanes -or $Key -or $Out -or $Keep -or $NoRerun -or $Down -or
        $NoPublish -or $PublishStats -or $NoCache -or $PSBoundParameters.ContainsKey('CacheGB') -or
        ($Target -and $Target -ne 'local'))) {
    Fail '-Clean runs nothing: it takes only -All, -KeepReports, -Reports and -Distro'
}
if ($PublishStats -and ($Quick -or $Groups -or $Skip -or $NoUnit -or $Templates -or $TemplateList -or $Ui -or $Shots -or
        $ShotList -or $Tooling -or $Plan -or $Lanes -or $Key -or $Out -or $Keep -or $NoRerun -or $Down -or
        $NoPublish -or $NoCache -or $PSBoundParameters.ContainsKey('CacheGB') -or ($Target -and $Target -ne 'local'))) {
    Fail '-PublishStats runs nothing: it takes only -Reports and -Distro'
}

$tree = (Resolve-Path (Join-Path $PSScriptRoot '..\..') -ErrorAction Stop).Path
if (-not (Test-Path (Join-Path $tree 'tests\regression\regression.sh'))) { Fail "No tests\regression\regression.sh under $tree" }
if (-not (Get-Command wsl.exe -ErrorAction SilentlyContinue)) {
    Fail 'wsl.exe is missing: install WSL and the Ubuntu distro, and turn on Docker Desktop''s WSL integration for it.'
}
if (Test-SpaceSetupElsewhere) {
    Fail ('the one-time set-up of the disks is under way in another window (Docker Desktop and WSL are stopped for ' +
        'it, a minute or so): start this again when it has ended')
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
$linuxState = "$linuxHome/gitberth-regression"
$reportsDir = "$linuxHome/gitberth-reports"
if ($Reports) {
    # As the distro sees it: ~ is its home, and a Windows path is turned into its /mnt one.
    $reportsDir = $Reports
    if ($Reports -match '^[A-Za-z]:[\\/]') { $reportsDir = (& wsl.exe -d $Distro --exec wslpath -a -u $Reports | Out-String).Trim() }
    elseif ($Reports -eq '~' -or $Reports.StartsWith('~/')) { $reportsDir = $linuxHome + $Reports.Substring(1) }
    if (-not $reportsDir) { Fail "-Reports: couldn't turn $Reports into a path in $Distro" }
}

# space.sh goes into the distro beside sync.sh (Unix line endings), so -Clean and the set-up's check run without the
# tree's copy. A one-time set-up whose window was closed midway may have left Docker Desktop stopped: started first.
$spaceText = [IO.File]::ReadAllText((Join-Path $tree 'tests\regression\space.sh')).Replace("`r`n", "`n")
[IO.File]::WriteAllText((Join-Path $state 'space.sh'), $spaceText, (New-Object Text.UTF8Encoding $false))
Resume-SpaceSetup -State $state -Distro $Distro
if ($Clean) {
    if ($All) {
        Say ("-Clean -All: everything of the framework's in Docker Desktop, its caches and the tree's copy, the report " +
            "folders in $reportsDir but the newest; then the space back to Windows")
    } else {
        Say ("-Clean: everything of the framework's in Docker Desktop, the report folders in $reportsDir but the " +
            "newest $KeepReports; then the space back to Windows")
    }
    $code = Invoke-RegressionClean -Distro $Distro -State $state -LinuxState $linuxState -LinuxHome $linuxHome `
        -Reports $reportsDir -KeepReports $KeepReports -All:$All
    if ($code -eq 2) { Say '-Clean changed nothing (above: why)'; exit 2 }
    $took = ((Get-Date) - $started).TotalSeconds
    Say ("-Clean done in {0}, exit code {1}" -f $(if ($took -lt 60) { '{0:N0} s' -f $took } else { '{0:N1} min' -f ($took / 60) }),
        $code)
    exit $code
}

# regression.sh's options.
$opts = @()
if ($Down) { $opts += '--down' }
if ($Plan) { $opts += '--plan' }
if ($Quick) { $opts += '--quick' }
if ($Groups) { $opts += '--groups'; $opts += ($Groups -replace ',', ' ').Trim() }
if ($Skip) { $opts += '--skip'; $opts += (($Skip.Trim() -replace '[\s,]+', ',').Trim(',')) }
if ($NoUnit) { $opts += '--no-unit' }
if ($TemplateList) { $opts += '--templates'; $opts += $TemplateList } elseif ($Templates) { $opts += '--templates' }
if ($Ui) { $opts += '--ui' }
if ($ShotList) { $opts += '--shots'; $opts += $ShotList } elseif ($Shots) { $opts += '--shots' }
if ($Tooling) { $opts += '--tooling' }
if ($Reports) { $opts += '--reports'; $opts += $reportsDir }
if ($Lanes -gt 0) { $opts += '--lanes'; $opts += "$Lanes" }
if ($Keep) { $opts += '--keep' }
if ($NoCache) { $opts += '--no-cache' }
if ($PSBoundParameters.ContainsKey('CacheGB')) { $opts += '--cache-gb'; $opts += "$CacheGB" }
if (-not $Down -and -not $Plan -and -not $PublishStats) { $opts += '--keep-reports'; $opts += "$KeepReports" }
if ($NoRerun) { $opts += '--no-rerun' }
if ($NoPublish) { $opts += '--no-publish' }
if ($PublishStats) {
    $which = $PublishStats
    # A Windows path (\\wsl.localhost\..., or a drive's) as the distro sees it.
    if ($which -match '^(\\\\|[A-Za-z]:\\)') { $which = (& wsl.exe -d $Distro --exec wslpath -a -u $which | Out-String).Trim() }
    $opts += '--publish-stats'; $opts += $which
}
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
Say "in ${Distro}: $linuxHome/gitberth-regression (tree copy, caches); reports in $reportsDir"
# The disks before the run (C:'s free space, each virtual disk's size on disk), for the report.
if (-not $Down -and -not $Plan -and -not $PublishStats) {
    $spaceDisks = @(Get-SpaceDisks $Distro)
    $spaceBefore = Measure-Space $spaceDisks
}
& wsl.exe -d $Distro --exec sh "$linuxHome/gitberth-regression/sync.sh" $linuxTree @opts
$rc = $LASTEXITCODE
if ($Down -or $Plan -or $PublishStats) { exit $rc }

$run = if (Test-Path $lastRun) { (Get-Content $lastRun -Raw).Trim() } else { '' }
if (-not $run -or $run -eq $before) {
    Say ("no report: the run didn't start (exit code {0})" -f $rc)
    exit $(if ($rc -ne 0) { $rc } else { 2 })
}
$winRun = (& wsl.exe -d $Distro --exec wslpath -w $run | Out-String).Trim()
$report = Join-Path $winRun 'report.md'
# The space back to Windows: both disks trimmed (the one-time set-up only said to be pending, if it is: -Clean does it),
# the figures into the report (before the -Out copy, so the copy has them).
Complete-RunSpace -Distro $Distro -State $state -LinuxState $linuxState -LinuxTree "$linuxState/tree" -Run $run `
    -WinRun $winRun -DiskList $spaceDisks -Before $spaceBefore -Keep:$Keep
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
