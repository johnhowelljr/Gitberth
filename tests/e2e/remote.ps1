<#
.SYNOPSIS
  Runs tests/e2e/run.sh on a Linux Docker host over SSH, from a Windows PC without Docker: coverage, the full suite, or
  any other command of it.

.DESCRIPTION
  It uploads this tree (the sample apps' own bin/ scripts too) to a folder of its own on the host, runs
  `sh tests/e2e/run.sh <command>` there, brings the host's tests/e2e/out back into this tree's tests/e2e/out (replacing
  it) and opens the coverage report when the run made one. The folder on the host is removed afterwards, whatever
  happened; the rigs stay up for the next run, as run.sh leaves them, until -Down.

  The host needs Docker that allows privileged containers, and sh, tar and base64. The user it signs in as needs
  Docker (root, or the docker group). Windows 10 and later have ssh, scp and tar.

.PARAMETER DockerHost
  user@host of the Docker host.
.PARAMETER Key
  An SSH private key; ssh's own keys and agent otherwise.
.PARAMETER Down
  Take the rigs down instead (run.sh down for the first rig, b and c): their engines, volumes and networks.
.PARAMETER Env
  NAME=VALUE pairs for run.sh, e.g. E2E_NUGET_VOLUME=dotnet-nuget.
.PARAMETER WithGit
  Upload .git too, for the commands that compare with git (impact, plan --base).
.PARAMETER NoOpen
  Don't open the report.

.EXAMPLE
  powershell -File tests\e2e\remote.ps1 -DockerHost root@dockerhost unit --coverage
  The unit tests, measured, and their report (a minute or two).
.EXAMPLE
  powershell -File tests\e2e\remote.ps1 -DockerHost root@dockerhost coverage --lanes 2
  The whole suite, measured: the merged report, the floors checked.
.EXAMPLE
  powershell -File tests\e2e\remote.ps1 -DockerHost root@dockerhost full --lanes 2
  The whole suite, before a release.
.EXAMPLE
  powershell -File tests\e2e\remote.ps1 -DockerHost root@dockerhost -Down
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory = $true)] [string] $DockerHost,
    [string] $Key = '',
    [switch] $Down,
    [string[]] $Env = @(),
    [switch] $WithGit,
    [switch] $NoOpen,
    [Parameter(ValueFromRemainingArguments = $true)] [string[]] $Run = @()
)
$ErrorActionPreference = 'Stop'
# The rig's output is UTF-8: a preview's app name, for one, isn't plain ASCII. (This file stays ASCII: Windows
# PowerShell reads a script without a byte-order mark in the system's code page.)
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$tree = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not (Test-Path (Join-Path $tree 'tests\e2e\run.sh'))) { throw "No tests\e2e\run.sh under $tree" }
if (-not $Down -and $Run.Count -eq 0) { throw 'Name a run.sh command, e.g. unit --coverage, coverage --lanes 2, full, or -Down. run.sh help lists them.' }
foreach ($e in $Env) { if ($e -notmatch '^[A-Za-z_][A-Za-z0-9_]*=') { throw "-Env takes NAME=VALUE: $e" } }

$ssh = @('-o', 'ConnectTimeout=20', '-o', 'ServerAliveInterval=30')
if ($Key) { $ssh = @('-i', $Key) + $ssh }
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$name = "gitberth-remote-$stamp"

# A word for sh, quoted.
function Quote([string] $s) { "'" + $s.Replace("'", "'\''") + "'" }

# A script run on the host with sh, its output shown as it comes (not returned); the host's exit code.
function Remote([string] $script) {
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("exec 2>&1`n" + $script.Replace("`r`n", "`n")))
    & ssh @ssh $DockerHost "echo $b64 | base64 -d | sh" | Out-Host
    return $LASTEXITCODE
}

$started = Get-Date
# The tree, without build output or an earlier run's; the samples apart, so their own bin/ scripts come along.
$tmp = [IO.Path]::GetTempPath()
$tgz = Join-Path $tmp "$name.tgz"
$samplesTgz = Join-Path $tmp "$name-samples.tgz"
$exclude = @('--exclude=bin', '--exclude=obj', '--exclude=.vs', '--exclude=TestResults', '--exclude=App_Data', '--exclude=samples',
             '--exclude=__pycache__', '--exclude=.pytest_cache', '--exclude=tests/e2e/out')
if (-not $WithGit) { $exclude += '--exclude=.git' }
Write-Host "[remote] uploading the tree to ${DockerHost}:~/$name"
& tar -czf $tgz -C $tree @exclude .
if ($LASTEXITCODE -ne 0) { throw 'tar failed' }
& tar -czf $samplesTgz -C (Join-Path $tree 'tests') samples
if ($LASTEXITCODE -ne 0) { throw 'tar of tests\samples failed' }
& scp @ssh -q $tgz $samplesTgz "${DockerHost}:/tmp/"
$copied = $LASTEXITCODE
Remove-Item $tgz, $samplesTgz -ErrorAction SilentlyContinue
if ($copied -ne 0) { throw "Copying the tree to $DockerHost failed" }

if ($Down) {
    $command = 'for i in "" b c; do E2E_INSTANCE=$i sh tests/e2e/run.sh down || rc=1; done'
} else {
    $vars = ($Env | ForEach-Object { $n, $v = $_ -split '=', 2; "$n=$(Quote $v)" }) -join ' '
    $command = "$vars sh tests/e2e/run.sh $(($Run | ForEach-Object { Quote $_ }) -join ' ')".Trim() + ' || rc=$?'
}
$script = @'
d="$HOME/@NAME@"
rm -rf "$d" && mkdir -p "$d"
tar -xzf /tmp/@NAME@.tgz -C "$d" && tar -xzf /tmp/@NAME@-samples.tgz -C "$d/tests" || { echo "[remote] unpacking failed"; rm -rf "$d" /tmp/@NAME@*; exit 1; }
rm -f /tmp/@NAME@.tgz /tmp/@NAME@-samples.tgz
cd "$d"
# A Windows checkout may have given the scripts Windows line endings (core.autocrlf): sh needs Unix ones.
find . -type f \( -name '*.sh' -o -path './tests/samples/*/bin/*' \) -exec sed -i 's/\r$//' {} +
rc=0
@COMMAND@
if [ -d tests/e2e/out ]; then tar -czf /tmp/@NAME@-out.tgz -C tests/e2e out; fi
cd / && rm -rf "$d"
echo "[remote] exit code $rc"
exit "$rc"
'@
$script = $script.Replace('@NAME@', $name).Replace('@COMMAND@', $command)

$ErrorActionPreference = 'Continue'
$rc = Remote $script

if (-not $Down) {
    # The host's tests/e2e/out, in place of this tree's.
    $outTgz = Join-Path $tmp "$name-out.tgz"
    & scp @ssh -q "${DockerHost}:/tmp/$name-out.tgz" $outTgz 2>$null
    if ($LASTEXITCODE -eq 0 -and (Test-Path $outTgz)) {
        $out = Join-Path $tree 'tests\e2e\out'
        if (Test-Path $out) { Remove-Item -Recurse -Force $out }
        & tar -xzf $outTgz -C (Join-Path $tree 'tests\e2e')
        Remove-Item $outTgz -ErrorAction SilentlyContinue
        Write-Host "[remote] the run's outputs: $out"
        $report = Join-Path $out 'coverage\index.html'
        if (Test-Path $report) {
            Write-Host "[remote] the coverage report: $report (summary: $(Join-Path $out 'coverage\summary.txt'))"
            if (-not $NoOpen) { Invoke-Item $report }
        }
    } else {
        Write-Host '[remote] the run left no tests/e2e/out'
    }
}
& ssh @ssh $DockerHost "rm -f /tmp/$name-out.tgz /tmp/$name.tgz /tmp/$name-samples.tgz; rm -rf ~/$name" 2>$null
Write-Host ("[remote] done in {0:N1} min, exit code {1}" -f ((Get-Date) - $started).TotalMinutes, $rc)
exit $rc
