# The disk space the regression runs use, on Windows (tests/regression/README.md, "Disk space"). Run-Regression.ps1
# dot-sources this file (Windows PowerShell 5.1; it stays ASCII: Windows PowerShell reads a script without a byte-order
# mark in the system's code page).
#
# A run's data lives in two virtual disks: the distro's (Ubuntu's ext4.vhdx: the tree's copy, the caches, the reports)
# and Docker Desktop's (docker_data.vhdx: the images, the rigs' volumes). What a run deletes in them is trimmed inside
# (the distro's disk is mounted with discard, and Docker Desktop runs fstrim after removals), but a .vhdx file that
# isn't sparse never shrinks, so Windows gets none of it back. Once, both files are compacted and made sparse (the
# one-time set-up, Invoke-SpaceSetup); from then on each trim gives the freed space back to Windows at once. The set-up
# stops Docker Desktop and WSL, which closes whatever else is open in them, so only -Clean does it, and only after
# asking (Confirm-SpaceSetup); a run never stops them: it says the set-up is pending. After every run the launcher trims
# both disks (fstrim as each distro's root), measures, and adds the figures to the run's raw/space.txt, which
# build_report.py turns into the report's Space rows.
#
# No administrator rights, and nothing asks for them: the files are the user's own (in %LOCALAPPDATA%), wsl.exe -u root
# is each distro's own root (not Windows'), and Docker Desktop's CLI stops and starts it as the user.

# The one-time set-up holds this named mutex while it runs (this Windows session's: Local\).
$script:SpaceSetupMutexName = 'Local\GitberthRegressionSpaceSetup'

function Write-SpaceLine([string] $Text, [string] $Color = '') {
    if ($Color) { Write-Host "[regression] $Text" -ForegroundColor $Color } else { Write-Host "[regression] $Text" }
}

# ---- Win32: a file's size on disk, FSCTL_SET_SPARSE, CompactVirtualDisk (C# 5: Windows PowerShell's compiler)

function Initialize-SpaceNative {
    if ('GitberthSpace.Native' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GitberthSpace
{
    public static class Native
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint GetCompressedFileSizeW(string fileName, out uint fileSizeHigh);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, ref byte inBuffer,
            uint inBufferSize, IntPtr outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped);

        [StructLayout(LayoutKind.Sequential)]
        private struct VirtualStorageType
        {
            public uint DeviceId;
            public Guid VendorId;
        }

        // OPEN_VIRTUAL_DISK_PARAMETERS, version 2 (the union's largest member is version 3's, hence the second GUID).
        [StructLayout(LayoutKind.Sequential)]
        private struct OpenParameters2
        {
            public int Version;
            public int GetInfoOnly;
            public int ReadOnly;
            public Guid ResiliencyGuid;
            public Guid SnapshotId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CompactParameters
        {
            public int Version;
            public uint Reserved;
        }

        [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
        private static extern int OpenVirtualDisk(ref VirtualStorageType storageType, string path, uint accessMask,
            uint flags, IntPtr parameters, out SafeFileHandle handle);

        [DllImport("virtdisk.dll", CharSet = CharSet.Unicode, EntryPoint = "OpenVirtualDisk")]
        private static extern int OpenVirtualDisk2(ref VirtualStorageType storageType, string path, uint accessMask,
            uint flags, ref OpenParameters2 parameters, out SafeFileHandle handle);

        [DllImport("virtdisk.dll")]
        private static extern int CompactVirtualDisk(SafeFileHandle disk, uint flags, ref CompactParameters parameters,
            IntPtr overlapped);

        private const uint GenericWrite = 0x40000000;
        private const uint OpenExisting = 3;
        private const uint FsctlSetSparse = 0x000900C4;
        private const uint VirtualDiskAccessGetInfo = 0x00080000;
        private const uint VirtualDiskAccessMetaops = 0x00200000;
        private const int ErrorInvalidParameter = 87;

        // What the file takes on its volume (less than its length when it's sparse or compressed), or -1.
        public static long OnDisk(string path)
        {
            uint high;
            uint low = GetCompressedFileSizeW(path, out high);
            if (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0)
            {
                return -1;
            }
            return ((long)high << 32) + low;
        }

        // FSCTL_SET_SPARSE (sparse true) or its undoing (false), on the file opened for writing and shared with nobody,
        // as wsl --manage --set-sparse does: 0, or the Win32 error (32: the file is open elsewhere, attached to a VM).
        public static int SetSparse(string path, bool sparse)
        {
            using (SafeFileHandle file = CreateFileW(path, GenericWrite, 0, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero))
            {
                if (file.IsInvalid)
                {
                    return Marshal.GetLastWin32Error();
                }
                byte value = sparse ? (byte)1 : (byte)0;
                uint returned;
                if (!DeviceIoControl(file, FsctlSetSparse, ref value, 1, IntPtr.Zero, 0, out returned, IntPtr.Zero))
                {
                    return Marshal.GetLastWin32Error();
                }
                return 0;
            }
        }

        // CompactVirtualDisk on the file while nothing has it attached (file-system-agnostic compaction: the blocks the
        // disk's own trims freed go back to Windows), as wsl --manage --compact does: OpenVirtualDisk for GET_INFO and
        // METAOPS, no flags (a version 2 open if that's refused). 0, or the Win32 error (32: the file is in use).
        public static int Compact(string path)
        {
            VirtualStorageType type = new VirtualStorageType();
            SafeFileHandle disk;
            int error = OpenVirtualDisk(ref type, path, VirtualDiskAccessGetInfo | VirtualDiskAccessMetaops, 0,
                IntPtr.Zero, out disk);
            if (error == ErrorInvalidParameter)
            {
                if (disk != null)
                {
                    disk.Dispose();
                }
                OpenParameters2 open = new OpenParameters2();
                open.Version = 2;
                error = OpenVirtualDisk2(ref type, path, 0, 0, ref open, out disk);
            }
            if (error != 0)
            {
                if (disk != null)
                {
                    disk.Dispose();
                }
                return error;
            }
            using (disk)
            {
                CompactParameters parameters = new CompactParameters();
                parameters.Version = 1;
                return CompactVirtualDisk(disk, 0, ref parameters, IntPtr.Zero);
            }
        }
    }
}
'@
}

# ---- the disks, and measuring them

# Where Docker Desktop's data disk may be: its default place, else under its custom location (settings-store.json's
# CustomWslDistroDir, which Settings > Resources > Advanced sets).
function Get-SpaceDockerDiskPlaces {
    $places = @(Join-Path $env:LOCALAPPDATA 'Docker\wsl\disk\docker_data.vhdx')
    $store = Join-Path $env:APPDATA 'Docker\settings-store.json'
    if (Test-Path -LiteralPath $store) {
        try {
            $dir = [string] (Get-Content -LiteralPath $store -Raw | ConvertFrom-Json).CustomWslDistroDir
            if ($dir) { $places += (Join-Path $dir 'disk\docker_data.vhdx'), (Join-Path $dir 'docker_data.vhdx') }
        } catch { }
    }
    return $places
}

# Docker Desktop's data disk, the first place it's at. $null when it isn't found: then nothing here touches it.
function Get-SpaceDockerDisk {
    foreach ($p in @(Get-SpaceDockerDiskPlaces)) { if (Test-Path -LiteralPath $p) { return $p } }
    return $null
}

# Get-SpaceDisks DISTRO: the virtual disks a run's data lives in (Id distro or docker, Name, Path). The distro's from its
# registration (HKCU\...\Lxss: BasePath and VhdFileName, as Microsoft's "How to manage WSL disk space" finds it).
function Get-SpaceDisks([string] $Distro) {
    $found = @()
    $lxss = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Lxss'
    foreach ($key in @(Get-ChildItem -LiteralPath $lxss -ErrorAction SilentlyContinue)) {
        $p = Get-ItemProperty -LiteralPath $key.PSPath -ErrorAction SilentlyContinue
        if (-not $p -or [string] $p.DistributionName -ne $Distro -or -not $p.BasePath) { continue }
        $file = if ($p.VhdFileName) { [string] $p.VhdFileName } else { 'ext4.vhdx' }
        $path = Join-Path ([string] $p.BasePath -replace '^\\\\\?\\', '') $file
        if (Test-Path -LiteralPath $path) {
            $found += New-Object psobject -Property @{ Id = 'distro'; Name = "$Distro's disk"; Path = $path }
        }
    }
    $docker = Get-SpaceDockerDisk
    if ($docker) { $found += New-Object psobject -Property @{ Id = 'docker'; Name = "Docker Desktop's disk"; Path = $docker } }
    return $found
}

# Measure-Space DISKS: the free space of C: (and of any other drive a disk is on), and each disk's length, size on disk
# (GetCompressedFileSizeW: what it takes on the drive; Explorer's "Size on disk") and sparse flag. Read-only, no rights
# needed, and it works while the disks are attached.
function Measure-Space([object[]] $DiskList) {
    Initialize-SpaceNative
    $letters = @('C')
    foreach ($d in $DiskList) {
        $x = $d.Path.Substring(0, 1).ToUpperInvariant()
        if ($letters -notcontains $x) { $letters += $x }
    }
    $free = @{}
    foreach ($x in $letters) {
        try { $free[$x] = [int64] (New-Object IO.DriveInfo $x).AvailableFreeSpace } catch { }
    }
    $measured = @{}
    foreach ($d in $DiskList) {
        $m = @{ Name = $d.Name; Drive = $d.Path.Substring(0, 2).ToUpperInvariant(); Exists = $false; Length = [int64] 0
            OnDisk = [int64] 0; Sparse = $false }
        $item = Get-Item -LiteralPath $d.Path -Force -ErrorAction SilentlyContinue
        if ($item) {
            $m.Exists = $true
            $m.Length = [int64] $item.Length
            $m.OnDisk = [GitberthSpace.Native]::OnDisk($d.Path)
            $m.Sparse = [bool] ($item.Attributes -band [IO.FileAttributes]::SparseFile)
        }
        $measured[$d.Id] = $m
    }
    return @{ Free = $free; Disks = $measured }
}

# Format-SpaceSize BYTES: 412.3 GB, 980 MB, 12 KB (powers of 1024, as Windows shows them; the same as build_report.py).
function Format-SpaceSize([double] $Bytes) {
    $inv = [Globalization.CultureInfo]::InvariantCulture
    $sign = if ($Bytes -lt 0) { '-' } else { '' }
    $b = [math]::Abs($Bytes)
    if ($b -ge 1GB) { return [string]::Format($inv, '{0}{1:F1} GB', $sign, $b / 1GB) }
    if ($b -ge 1MB) { return [string]::Format($inv, '{0}{1:F0} MB', $sign, $b / 1MB) }
    return [string]::Format($inv, '{0}{1:F0} KB', $sign, $b / 1KB)
}

# ---- WSL and Docker Desktop, as they are

# Invoke-SpaceWsl ARGS: wsl.exe with its own messages in UTF-8 (WSL_UTF8=1; else they're UTF-16, which a console
# that reads them as text shows spaced out). Its output goes on; $LASTEXITCODE is wsl.exe's.
function Invoke-SpaceWsl([string[]] $Arguments) {
    $old = $env:WSL_UTF8
    $env:WSL_UTF8 = '1'
    try { & wsl.exe @Arguments } finally { $env:WSL_UTF8 = $old }
}

# The distros registered for this user (HKCU\...\Lxss).
function Get-SpaceDistroNames {
    $lxss = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Lxss'
    @(Get-ChildItem -LiteralPath $lxss -ErrorAction SilentlyContinue | ForEach-Object {
        [string] (Get-ItemProperty -LiteralPath $_.PSPath -ErrorAction SilentlyContinue).DistributionName
    } | Where-Object { $_ })
}

# The distros running now (wsl --list --running --quiet; only registered names count, so its message when none runs,
# in any language, doesn't).
function Get-SpaceRunningDistros {
    $out = @(Invoke-SpaceWsl @('--list', '--running', '--quiet') 2>$null)
    $names = @(Get-SpaceDistroNames)
    @($out | ForEach-Object { ([string] $_ -replace "`0", '').Trim() } | Where-Object { $_ -and $names -contains $_ })
}

# WSL's version (wsl --version's first number), or $null for a WSL without --version (the inbox one).
function Get-SpaceWslVersion {
    $out = (Invoke-SpaceWsl @('--version') 2>$null | Out-String) -replace "`0", ''
    $m = [regex]::Match($out, '(\d+)\.(\d+)\.(\d+)')
    if (-not $m.Success) { return $null }
    return [version] ('{0}.{1}.{2}' -f $m.Groups[1].Value, $m.Groups[2].Value, $m.Groups[3].Value)
}

# Docker Desktop's CLI (docker.exe, whose "desktop" commands stop and start it): on PATH, else where Docker Desktop puts
# it (a per-user install, or one for all users). $null when there's none.
function Get-SpaceDockerCli {
    $c = Get-Command docker.exe -ErrorAction SilentlyContinue
    if ($c) { return $c.Source }
    foreach ($p in @((Join-Path $env:LOCALAPPDATA 'Programs\DockerDesktop\resources\bin\docker.exe'),
            (Join-Path $env:ProgramFiles 'Docker\Docker\resources\bin\docker.exe'))) {
        if (Test-Path -LiteralPath $p) { return $p }
    }
    return $null
}

# Docker Desktop's state as its CLI tells it (docker desktop status: running, stopped, ...).
function Get-SpaceDockerStatus {
    $cli = Get-SpaceDockerCli
    if (-not $cli) { return 'not found (no docker.exe)' }
    $json = (& $cli desktop status --format json 2>$null | Out-String)
    if ($LASTEXITCODE -ne 0 -or -not $json.Trim()) { return 'unknown' }
    try { return [string] (ConvertFrom-Json $json).Status } catch { return 'unknown' }
}

function Test-SpaceKubernetes {
    $store = Join-Path $env:APPDATA 'Docker\settings-store.json'
    if (-not (Test-Path -LiteralPath $store)) { return $false }
    try { return [bool] (Get-Content -LiteralPath $store -Raw | ConvertFrom-Json).KubernetesEnabled } catch { return $false }
}

# Wait-SpaceDocker DISTRO SECONDS: true once docker info answers in the distro (the WSL integration is up again).
function Wait-SpaceDocker([string] $Distro, [int] $Seconds = 300) {
    $until = (Get-Date).AddSeconds($Seconds)
    do {
        & wsl.exe -d $Distro --exec docker info 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) { return $true }
        Start-Sleep -Seconds 5
    } while ((Get-Date) -lt $until)
    return $false
}

# Start-SpaceDocker DISTRO: docker desktop start, then docker info from the distro; twice at most.
function Start-SpaceDocker([string] $Distro) {
    $cli = Get-SpaceDockerCli
    if (-not $cli) { return $false }
    for ($i = 1; $i -le 2; $i++) {
        Write-SpaceLine 'starting Docker Desktop again, and waiting until docker info answers in the distro'
        # Its output to the window: a function's own output is what it returns.
        & $cli desktop start --timeout 600 | Out-Host
        if (Wait-SpaceDocker $Distro 300) { return $true }
    }
    return $false
}

# ---- key=value files: a run's raw/space.txt, STATE/space-setup.txt (the set-up's own state)

function Read-SpaceRecord([string] $Path) {
    $r = @{}
    if (-not (Test-Path -LiteralPath $Path)) { return $r }
    foreach ($line in [IO.File]::ReadAllLines($Path)) {
        if ($line.StartsWith('#')) { continue }
        $i = $line.IndexOf('=')
        if ($i -gt 0) { $r[$line.Substring(0, $i).Trim()] = $line.Substring($i + 1).Trim() }
    }
    return $r
}

function Get-SpaceSetupState([string] $State) { Read-SpaceRecord (Join-Path $State 'space-setup.txt') }

function Set-SpaceSetupState([string] $State, [string] $Phase, [string] $Note) {
    $text = "phase=$Phase`nat=$([DateTimeOffset]::UtcNow.ToUnixTimeSeconds())`nnote=$Note`n"
    try { [IO.File]::WriteAllText((Join-Path $State 'space-setup.txt'), $text, (New-Object Text.UTF8Encoding $false)) } catch { }
}

# Invoke-SpaceCheck DISTRO LINUX_STATE: space.sh check's answer (docker, run, framework, others, volumes).
function Invoke-SpaceCheck([string] $Distro, [string] $LinuxState) {
    $r = @{}
    foreach ($line in @(& wsl.exe -d $Distro --exec sh "$LinuxState/space.sh" check --state $LinuxState 2>$null)) {
        $s = [string] $line
        $i = $s.IndexOf('=')
        if ($i -gt 0) { $r[$s.Substring(0, $i)] = $s.Substring($i + 1).Trim() }
    }
    return $r
}

# ---- giving the space back

# Invoke-SpaceTrim DISTRO: fstrim on the distro's disk and on Docker Desktop's (as each distro's root): the blocks
# deleted files left are given back to the disk, and by a sparse disk to Windows. sync first: what was deleted a moment
# ago is free only once the filesystem's journal has committed it (ext4 does every 5 s), and fstrim skips it till
# then. Docker Desktop's is trimmed only while its distro runs (wsl.exe -d docker-desktop would start it otherwise).
# Returns, for each (distro, docker), ok, failed: ... or skipped: ..., and how much Docker Desktop's disk holds (df's
# used KB: docker_used; the distro's is space.sh sizes').
function Invoke-SpaceTrim([string] $Distro) {
    $r = @{}
    & wsl.exe -d $Distro -u root --exec /bin/sync 2>$null | Out-Null
    & wsl.exe -d $Distro -u root --exec /sbin/fstrim / 2>$null | Out-Null
    $r['distro'] = if ($LASTEXITCODE -eq 0) { 'ok' } else { "failed: fstrim / answered $LASTEXITCODE" }
    if (@(Get-SpaceRunningDistros) -contains 'docker-desktop') {
        & wsl.exe -d docker-desktop -u root --exec /bin/sync 2>$null | Out-Null
        & wsl.exe -d docker-desktop -u root --exec /sbin/fstrim /mnt/docker-desktop-disk 2>$null | Out-Null
        $r['docker'] = if ($LASTEXITCODE -eq 0) { 'ok' } else { "failed: fstrim /mnt/docker-desktop-disk answered $LASTEXITCODE" }
        $df = @(& wsl.exe -d docker-desktop -u root --exec df -Pk /mnt/docker-desktop-disk 2>$null)
        if ($LASTEXITCODE -eq 0 -and $df.Count -ge 2) {
            $f = ([string] $df[-1]).Split(' ', [StringSplitOptions]::RemoveEmptyEntries)
            if ($f.Count -ge 3) { $r['docker_used'] = $f[2] }
        }
    } else {
        $r['docker'] = "skipped: Docker Desktop's distro isn't running"
    }
    return $r
}

# ---- the one-time set-up

# Test-SpaceSetupSafe: $null when the set-up may stop Docker Desktop and WSL now, else why not. Safe means: WSL 3.0.2 or
# later (sparse disks without --allow-unsafe), Docker Desktop running with its CLI (docker desktop, 4.37 and later), no
# regression run and no rig in use, no container of the framework's running, no container and no volume that isn't
# the framework's, no WSL distro running but this one and docker-desktop, and Docker Desktop's Kubernetes off. What
# else is open in WSL (a terminal, an editor) only Confirm-SpaceSetup's question covers.
function Test-SpaceSetupSafe {
    param([string] $Distro, [string] $LinuxState)
    $v = Get-SpaceWslVersion
    if (-not $v) { return "this WSL doesn't tell its version (wsl --version): it predates sparse disks (wsl --update)" }
    if ($v -lt [version] '3.0.2') { return "WSL $v makes a disk sparse only with --allow-unsafe; 3.0.2 and later don't need it (wsl --update)" }
    $cli = Get-SpaceDockerCli
    if (-not $cli) { return "Docker Desktop's CLI (docker.exe) isn't there to stop and start it with" }
    & $cli desktop version 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { return "Docker Desktop has no CLI to stop and start it with (docker desktop: 4.37 and later)" }
    $c = Invoke-SpaceCheck $Distro $LinuxState
    if ($c['docker'] -ne 'ok') { return "Docker isn't reachable from $Distro" }
    if ($c['run'] -ne 'free') { return 'a regression run, or a run.sh holding a rig, is under way' }
    if ($c['framework']) { return "the framework's containers are running ($($c['framework']))" }
    if ($c['others']) { return "Docker Desktop has containers that aren't the framework's ($($c['others']))" }
    if ($c['volumes']) { return "Docker Desktop has volumes that aren't the framework's ($($c['volumes']))" }
    $status = Get-SpaceDockerStatus
    if ($status -ne 'running') { return "Docker Desktop is $status" }
    $other = @(Get-SpaceRunningDistros | Where-Object { $_ -ne $Distro -and $_ -ne 'docker-desktop' })
    if ($other.Count) { return "other WSL distros are running ($($other -join ', '))" }
    if (Test-SpaceKubernetes) { return "Docker Desktop's Kubernetes is on" }
    return $null
}

# Get-SpaceSetupTodo DISKS MEASURED: the disks (Get-SpaceDisks) that aren't sparse yet, by Measure-Space's figures.
function Get-SpaceSetupTodo([object[]] $DiskList, [hashtable] $Measured) {
    @($DiskList | Where-Object { $Measured.Disks[$_.Id].Exists -and -not $Measured.Disks[$_.Id].Sparse })
}

# Get-SpacePendingLine DISKS [WHY]: the line a run records (and a -Clean that didn't do it) while the set-up waits.
function Get-SpacePendingLine([object[]] $Todo, [string] $Why = '') {
    $names = @($Todo | ForEach-Object { $_.Name }) -join ' and '
    $them = if (@($Todo).Count -gt 1) { 'them' } else { 'it' }
    return ("pending: $names not sparse yet, so what's deleted in $them doesn't go back to Windows" +
        $(if ($Why) { " ($Why)" } else { '' }) + "; Run-Regression.cmd -Clean makes $them sparse, after asking (the " +
        'one-time set-up: Docker Desktop and WSL stop for a minute or so)')
}

# Get-SpaceOpenSessions: what stopping WSL and Docker Desktop would close, as far as Windows shows it: each WSL session
# that isn't Docker Desktop's own (wsl.exe: a terminal, an editor, a script) and each docker CLI at work (docker.exe,
# docker-compose.exe: a build, a pull), with what started it. Not what runs inside a distro by itself. One that another
# of them started is part of it (System32's wsl.exe starts WSL's own), so it isn't listed again.
function Get-SpaceOpenSessions {
    $all = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)
    $names = @{}
    foreach ($p in $all) { $names[[int] $p.ProcessId] = [string] $p.Name }
    $cli = '^(wsl|docker|docker-compose)\.exe$'
    @($all | Where-Object { $_.Name -match $cli -and [int] $_.ParentProcessId -ne $PID } |
        ForEach-Object {
            $parent = $names[[int] $_.ParentProcessId]
            if ($parent -notlike 'com.docker.*' -and $parent -ne 'Docker Desktop.exe' -and $parent -notmatch $cli) {
                '{0} (from {1})' -f $_.Name, $(if ($parent) { $parent } else { 'a process that has ended' })
            }
        })
}

# Confirm-SpaceSetup DISTRO NAMES: -Clean's question before the set-up stops Docker Desktop and WSL, after saying what
# that closes. $true for yes, $false for no, and $null when this window takes no input (it isn't asked: nothing stops).
function Confirm-SpaceSetup([string] $Distro, [string] $Names) {
    Write-SpaceLine ("one-time set-up: $Names not sparse yet, so Windows doesn't get back what's deleted in them. To " +
        "compact them and make them sparse, Docker Desktop and WSL stop for a minute or so, and everything open in WSL " +
        "closes: terminals and editors on $Distro, and anything running in it.")
    return (Read-SpaceStopAnswer $Distro)
}

# Read-SpaceStopAnswer DISTRO: what stopping Docker Desktop and WSL would close (Get-SpaceOpenSessions), then the y/N
# question: $true for yes, $false for no, $null when this window takes no input (nobody is asked).
function Read-SpaceStopAnswer([string] $Distro) {
    $open = @(Get-SpaceOpenSessions)
    if ($open.Count) {
        Write-SpaceLine ('open now, and closing with it: ' + ($open -join ', ')) 'Yellow'
    } else {
        Write-SpaceLine "nothing of WSL's or Docker's is open from Windows now (what runs in $Distro by itself stops too)"
    }
    $noInput = $true
    try { $noInput = [Console]::IsInputRedirected -or -not [Environment]::UserInteractive } catch { }
    if ($noInput) { return $null }
    $answer = Read-Host '[regression] stop Docker Desktop and WSL for it now? y/N'
    return [bool] ([string] $answer -match '^\s*y(es)?\s*$')
}

# The distro's disk: compacted by WSL itself (wsl --manage --compact, 3.0.1 and later: it trims the disk offline first),
# then made sparse (wsl --manage --set-sparse true). Both want the distro stopped: if something started it again
# meanwhile (a terminal, an editor), it's left running, and the next -Clean tries again.
function Set-SpaceDistroSparse([string] $Distro) {
    Write-SpaceLine "compacting $Distro's disk (wsl --manage $Distro --compact)"
    Invoke-SpaceWsl @('--manage', $Distro, '--compact') | Out-Host
    $compact = $LASTEXITCODE
    Write-SpaceLine "making $Distro's disk sparse (wsl --manage $Distro --set-sparse true)"
    Invoke-SpaceWsl @('--manage', $Distro, '--set-sparse', 'true') | Out-Host
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        $note = "wsl --manage --set-sparse true answered $code"
        if (@(Get-SpaceRunningDistros) -contains $Distro) {
            $note += " ($Distro was started again meanwhile, and is left running: the next -Clean tries again)"
        }
        return @{ Ok = $false; Note = $note }
    }
    $note = if ($compact -ne 0) { "not compacted (wsl --manage --compact answered $compact)" } else { '' }
    return @{ Ok = $true; Note = $note }
}

# Docker Desktop's disk: no WSL command covers it (it's no distro's own), so the same two calls WSL makes, on the file:
# CompactVirtualDisk (file-system-agnostic: what Docker Desktop's trims freed goes back) and FSCTL_SET_SPARSE. Both need
# the file closed (Docker Desktop stopped, WSL shut down); "in use" (32) is tried again for up to 30 s.
function Set-SpaceFileSparse([string] $Path) {
    Initialize-SpaceNative
    Write-SpaceLine "compacting Docker Desktop's disk ($(Format-SpaceSize ([GitberthSpace.Native]::OnDisk($Path))) on disk now)"
    $code = 0
    for ($i = 0; $i -lt 15; $i++) {
        $code = [GitberthSpace.Native]::Compact($Path)
        if ($code -ne 32) { break }
        Start-Sleep -Seconds 2
    }
    $note = if ($code -ne 0) { "not compacted (CompactVirtualDisk: error $code)" } else { '' }
    Write-SpaceLine "making Docker Desktop's disk sparse (FSCTL_SET_SPARSE)"
    for ($i = 0; $i -lt 15; $i++) {
        $code = [GitberthSpace.Native]::SetSparse($Path, $true)
        if ($code -ne 32) { break }
        Start-Sleep -Seconds 2
    }
    if ($code -ne 0) { return @{ Ok = $false; Note = "FSCTL_SET_SPARSE: error $code" + $(if ($code -eq 32) { ' (the file is in use)' } else { '' }) } }
    return @{ Ok = $true; Note = $note }
}

# The set-up's watchdog: a hidden PowerShell of its own (Start-SpaceWatchdog writes this to a file in %TEMP%), so that
# Docker Desktop starts again even when the launcher's window is closed (or killed) while the set-up has it stopped,
# when the launcher's own finally can't run. It starts itself once more and the first one ends (-Detach), so it's in no
# process tree of the launcher's. It opens the set-up's mutex, says it's ready (the launcher's event), then waits for
# the mutex: released, the set-up ended and started Docker Desktop itself, so it does nothing; abandoned (the window
# went midway), it waits while WSL still works on a disk (wsl --manage), then runs docker desktop start. It never reads
# the distro's files (\\wsl.localhost would start the distro the set-up has stopped), gives up after 3 hours, and
# deletes its file.
$script:SpaceWatchdogScript = @'
param([string] $Mutex, [string] $Ready, [string] $Cli, [switch] $Detach)
# Gitberth's regression launcher: the one-time set-up's watchdog (tests/regression/space.ps1, Start-SpaceWatchdog).
if ($Detach) {
    $line = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "{0}"' -f $PSCommandPath
    $line += ' -Mutex "{0}" -Ready "{1}" -Cli "{2}"' -f $Mutex, $Ready, $Cli
    Start-Process powershell.exe -WindowStyle Hidden -ArgumentList $line
    exit 0
}
$m = $null
$mine = $false
try {
    $m = New-Object Threading.Mutex($false, $Mutex)
    try {
        $e = [Threading.EventWaitHandle]::OpenExisting($Ready)
        [void] $e.Set()
        $e.Dispose()
    } catch { }
    $abandoned = $false
    try {
        $mine = $m.WaitOne([TimeSpan]::FromHours(3))
    } catch [Threading.AbandonedMutexException] {
        $mine = $true
        $abandoned = $true
    }
    if ($abandoned) {
        $until = (Get-Date).AddMinutes(15)
        while ((Get-Date) -lt $until -and @(Get-CimInstance Win32_Process -Filter "Name = 'wsl.exe'" -ErrorAction Ignore |
                Where-Object { [string] $_.CommandLine -match '\s--manage\s' }).Count) {
            Start-Sleep -Seconds 5
        }
        & $Cli desktop start --timeout 600 2>&1 | Out-Null
    }
} finally {
    if ($m) {
        if ($mine) { try { $m.ReleaseMutex() } catch { } }
        $m.Dispose()
    }
    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
}
'@

# Start-SpaceWatchdog CLI [MUTEX]: the watchdog above, started with the set-up's mutex held, before Docker Desktop is
# stopped. True once it's ready (it holds a handle to the mutex, so the mutex outlives this window); false when it
# isn't within a minute (then the set-up doesn't stop anything).
function Start-SpaceWatchdog([string] $Cli, [string] $MutexName = $script:SpaceSetupMutexName) {
    $id = [guid]::NewGuid().ToString('N')
    $file = Join-Path ([IO.Path]::GetTempPath()) "gitberth-space-watchdog-$id.ps1"
    $readyName = "Local\GitberthRegressionSpaceWatch-$id"
    $ready = New-Object Threading.EventWaitHandle($false, [Threading.EventResetMode]::ManualReset, $readyName)
    try {
        [IO.File]::WriteAllText($file, $script:SpaceWatchdogScript, (New-Object Text.UTF8Encoding $false))
        $line = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "{0}"' -f $file
        $line += ' -Mutex "{0}" -Ready "{1}" -Cli "{2}" -Detach' -f $MutexName, $readyName, $Cli
        Start-Process powershell.exe -WindowStyle Hidden -ErrorAction Stop -ArgumentList $line
        if ($ready.WaitOne([TimeSpan]::FromSeconds(60))) { return $true }
        Write-SpaceLine "the set-up's watchdog didn't say it was ready within a minute" 'Yellow'
    } catch {
        Write-SpaceLine "the set-up's watchdog couldn't start: $($_.Exception.Message)" 'Yellow'
    } finally {
        $ready.Dispose()
    }
    Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
    return $false
}

# Invoke-SpaceSetup: the one-time set-up (-Clean, once asked: Confirm-SpaceSetup). Each disk that isn't sparse yet is
# compacted (what's free in it now goes back to Windows) and made sparse (what's freed later goes back at each trim).
# Only when Test-SpaceSetupSafe finds it safe (checked again here, as the question may have waited) and its watchdog
# is ready; it stops Docker Desktop (docker desktop stop) and WSL (wsl --shutdown) for it, and always starts Docker
# Desktop again and waits until docker info answers in the distro before it returns (the watchdog does, when this
# window is closed midway). If Docker Desktop doesn't come back with its disk sparse, the disk is made whole again (not
# sparse) and Docker Desktop started once more. Returns a line for the report: "not needed ...", "skipped: why",
# "done ...: what" or "failed: why". It holds a named mutex meanwhile (Test-SpaceSetupElsewhere).
function Invoke-SpaceSetup {
    param([string] $Distro, [object[]] $DiskList, [string] $State, [string] $LinuxState)
    $now = Measure-Space $DiskList
    $todo = @(Get-SpaceSetupTodo $DiskList $now)
    if ($todo.Count -eq 0) { return 'not needed (the disks are sparse)' }
    $mutex = New-Object Threading.Mutex($false, $script:SpaceSetupMutexName)
    try { $mine = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $mine = $true }
    if (-not $mine) {
        $mutex.Dispose()
        return 'skipped: another window is doing it now'
    }
    try {
        return (Invoke-SpaceSetupHeld -Distro $Distro -DiskList $DiskList -State $State -LinuxState $LinuxState `
            -Now $now -Todo $todo)
    } finally {
        $mutex.ReleaseMutex()
        $mutex.Dispose()
    }
}

# Invoke-SpaceSetupHeld: Invoke-SpaceSetup's work, with its mutex held.
function Invoke-SpaceSetupHeld {
    param([string] $Distro, [object[]] $DiskList, [string] $State, [string] $LinuxState, [hashtable] $Now,
        [object[]] $Todo)
    $now = $Now
    $todo = $Todo
    $why = Test-SpaceSetupSafe -Distro $Distro -LinuxState $LinuxState
    if ($why) {
        Write-SpaceLine "one-time set-up skipped: $why; the next -Clean tries again" 'Yellow'
        return "skipped: $why"
    }
    $cli = Get-SpaceDockerCli
    if (-not (Start-SpaceWatchdog $cli)) {
        $why = "its watchdog, which starts Docker Desktop again if this window is closed midway, didn't start"
        Write-SpaceLine "one-time set-up skipped: $why; the next -Clean tries again" 'Yellow'
        return "skipped: $why"
    }
    $names = @($todo | ForEach-Object { $_.Name }) -join ' and '
    Write-SpaceLine ("one-time set-up: $names compacted and made sparse, so that from now on what a run deletes " +
        "goes back to Windows. Docker Desktop stops and starts again, and WSL stops (anything open in $Distro " +
        'closes): a minute or so. Leave this window open until it has ended.')
    Set-SpaceSetupState $State 'running' "started $(Get-Date -Format 'yyyy-MM-dd HH:mm')"
    $started = Get-Date
    $ok = $true
    $notes = New-Object Collections.Generic.List[string]
    $stopped = $false
    $dockerPath = $null
    $back = $true
    try {
        # Counted as stopped from the first try on: a stop that timed out midway may have stopped part of it, and the
        # finally below starts it again either way (a start of a running Docker Desktop returns at once).
        $stopped = $true
        Write-SpaceLine 'stopping Docker Desktop (docker desktop stop), then WSL (wsl --shutdown)'
        & $cli desktop stop --timeout 300 | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "docker desktop stop answered $LASTEXITCODE" }
        Invoke-SpaceWsl @('--shutdown') | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "wsl --shutdown answered $LASTEXITCODE" }
        foreach ($d in $todo) {
            if ($d.Id -eq 'distro') {
                $r = Set-SpaceDistroSparse $Distro
            } else {
                $r = Set-SpaceFileSparse $d.Path
                if ($r.Ok) { $dockerPath = $d.Path }
            }
            if (-not $r.Ok) { $ok = $false }
            if ($r.Note) { $notes.Add("$($d.Name): $($r.Note)") }
        }
    } catch {
        $ok = $false
        $notes.Add([string] $_.Exception.Message)
    } finally {
        if ($stopped) {
            $back = Start-SpaceDocker $Distro
            if (-not $back -and $dockerPath) {
                $notes.Add("Docker Desktop didn't come back with its disk sparse, so its disk was made whole again")
                & $cli desktop stop --timeout 300 | Out-Host
                Invoke-SpaceWsl @('--shutdown') | Out-Host
                $undo = [GitberthSpace.Native]::SetSparse($dockerPath, $false)
                if ($undo -ne 0) { $notes.Add("making it whole again failed (error $undo)") }
                $back = Start-SpaceDocker $Distro
            }
            if (-not $back) {
                $ok = $false
                $notes.Add("Docker Desktop didn't answer within 10 minutes of starting: start it from the Start menu")
            }
            # How it ended, at once (the line below adds the figures): from here on, a closed window leaves nothing
            # stopped, and Resume-SpaceSetup has nothing to mend.
            Set-SpaceSetupState $State $(if ($ok) { 'done' } else { 'failed' }) ($notes -join '; ')
        }
    }
    $took = ((Get-Date) - $started).TotalMinutes
    $after = Measure-Space $DiskList
    $done = @($todo | ForEach-Object {
        $b = $now.Disks[$_.Id]
        $a = $after.Disks[$_.Id]
        '{0} {1} -> {2} on disk{3}' -f $_.Name, (Format-SpaceSize $b.OnDisk), (Format-SpaceSize $a.OnDisk),
            $(if ($a.Sparse) { ', sparse' } else { ', not sparse' })
    }) -join '; '
    $when = [string]::Format([Globalization.CultureInfo]::InvariantCulture, '{0:yyyy-MM-dd HH:mm}, {1:F1} min with Docker Desktop and WSL stopped',
        $started, $took)
    $line = if ($ok) { "done $($when): $done" } else { "failed ($when): $($notes -join '; ') ($done)" }
    if ($ok -and $notes.Count) { $line += " ($($notes -join '; '))" }
    Set-SpaceSetupState $State $(if ($ok) { 'done' } else { 'failed' }) $line
    Write-SpaceLine "one-time set-up $line" $(if ($ok) { '' } else { 'Yellow' })
    return $line
}

# Test-SpaceSetupElsewhere: true while a one-time set-up runs in another window (it holds the named mutex; Windows lets
# go of it when that window closes). The launcher checks it before it touches WSL: the set-up has stopped WSL and Docker
# Desktop, and wants them stopped until it's done.
function Test-SpaceSetupElsewhere {
    $mutex = New-Object Threading.Mutex($false, $script:SpaceSetupMutexName)
    try {
        try { $free = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $free = $true }
        if ($free) { $mutex.ReleaseMutex() }
        return (-not $free)
    } finally {
        $mutex.Dispose()
    }
}

# Resume-SpaceSetup STATE DISTRO: a set-up (or a new disk for Docker Desktop) whose window was closed midway may have
# left Docker Desktop stopped (its watchdog starts it again, unless it was stopped too): it's started again, and the
# set-up counts as failed (the next -Clean asks again). Then Resume-SpaceRenew.
function Resume-SpaceSetup([string] $State, [string] $Distro) {
    if (Test-SpaceSetupElsewhere) { return }
    $s = Get-SpaceSetupState $State
    if ($s['phase'] -eq 'running') {
        if ((Get-SpaceDockerStatus) -ne 'running') {
            Write-SpaceLine 'a one-time set-up that was stopped midway left Docker Desktop stopped: starting it again'
            [void] (Start-SpaceDocker $Distro)
        }
        Set-SpaceSetupState $State 'failed' 'stopped midway (its window was closed)'
    }
    Resume-SpaceRenew $Distro
}

# Resume-SpaceRenew DISTRO: a new disk for Docker Desktop that was stopped midway may have left the old file aside
# (docker_data.vhdx.gitberth-old). Docker Desktop running on a new disk: the old one is deleted (it held nothing, as was
# checked before it moved). No disk in its place (Docker Desktop hasn't started since): the old one is put back, and
# Docker Desktop started.
function Resume-SpaceRenew([string] $Distro) {
    foreach ($p in @(Get-SpaceDockerDiskPlaces)) {
        $old = "$p.gitberth-old"
        if (-not (Test-Path -LiteralPath $old)) { continue }
        if (Test-Path -LiteralPath $p) {
            if ((Get-SpaceDockerStatus) -ne 'running') { continue }
            try {
                Remove-Item -LiteralPath $old -Force -ErrorAction Stop
                Write-SpaceLine "deleted Docker Desktop's old disk ($old), which a new one replaced in a -Clean stopped midway"
            } catch {
                Write-SpaceLine "Docker Desktop's old disk ($old) couldn't be deleted: $($_.Exception.Message)" 'Yellow'
            }
        } else {
            try {
                [IO.File]::Move($old, $p)
                Write-SpaceLine "put Docker Desktop's disk back ($p): a -Clean making it anew was stopped midway"
            } catch {
                Write-SpaceLine "Docker Desktop's disk couldn't be put back from $($old): $($_.Exception.Message)" 'Yellow'
                continue
            }
            if ((Get-SpaceDockerStatus) -ne 'running') { [void] (Start-SpaceDocker $Distro) }
        }
    }
}

# ---- a new disk for Docker Desktop

# A sparse disk keeps, after its trims, what its filesystem still has in use: the files, and the filesystem's own
# records. A whole run leaves the second big on Docker Desktop's disk: its 1 TB ext4 has 16 GB of inode tables, which
# the millions of files the rigs unpack are written in all over, and a trim frees free blocks, never an inode table. So
# the disk keeps 10 GB and more on C: while it holds next to nothing (on the PC in README.md: 14.2 GB for 1.4 GB, its
# ISO cache). A compaction can't free them either (and Windows refuses one on a sparse disk). Only a new disk does:
# Docker Desktop makes one as it starts when its file isn't there, as its own Troubleshoot > Clean / Purge data does.
# -Clean does it, after asking, when the disk takes at least this much more than it holds and Docker holds nothing.
$script:SpaceRenewMinimum = 4GB
# What Docker Desktop keeps in its disk's data folder (/mnt/docker-desktop-disk/data) when it holds nothing: under 1 MB
# on a new disk. More than this, and something lives there that a new disk wouldn't have (a synchronized file share's
# copy, say): then it isn't made anew.
$script:SpaceRenewDataMaxKb = 65536

# Get-SpaceDockerDataKb: what Docker Desktop keeps in its disk's data folder (the engine's images, containers, volumes and
# build cache, containerd's, and its own state; not its ISO cache, which it makes again), in KB as du counts it, or
# $null when it can't be told (its distro isn't running: wsl.exe -d would start it).
function Get-SpaceDockerDataKb {
    if (@(Get-SpaceRunningDistros) -notcontains 'docker-desktop') { return $null }
    $out = @(& wsl.exe -d docker-desktop -u root --exec du -sxk /mnt/docker-desktop-disk/data 2>$null)
    if ($LASTEXITCODE -ne 0 -or -not $out.Count) { return $null }
    $f = ([string] $out[-1]).Split([char[]] "`t ", [StringSplitOptions]::RemoveEmptyEntries)
    $kb = [int64] 0
    if ($f.Count -ge 1 -and [int64]::TryParse($f[0], [ref] $kb)) { return $kb }
    return $null
}

# Get-SpaceRenewOffer MEASURED TRIMS: when Docker Desktop's disk takes at least $SpaceRenewMinimum more on its drive than
# it holds (df's used, after the trim): what it takes (OnDisk), what it holds (Used) and the rest (Residue). Else $null,
# and when what it holds isn't known (no trim: -Keep, or its distro wasn't running).
function Get-SpaceRenewOffer([hashtable] $Measured, [hashtable] $Trims) {
    $d = $Measured.Disks['docker']
    if (-not $d -or -not $d.Exists -or -not $Trims -or -not $Trims.ContainsKey('docker_used')) { return $null }
    $used = [int64] $Trims['docker_used'] * 1KB
    $residue = [int64] $d.OnDisk - $used
    if ($residue -lt $script:SpaceRenewMinimum) { return $null }
    return @{ OnDisk = [int64] $d.OnDisk; Used = $used; Residue = $residue }
}

# Get-SpaceRenewPendingLine OFFER [WHY]: the line a run records (and a -Clean that didn't do it) while the rest waits.
function Get-SpaceRenewPendingLine([hashtable] $Offer, [string] $Why = '') {
    return ("pending: Docker Desktop's disk takes $(Format-SpaceSize $Offer.OnDisk) on its drive for the " +
        "$(Format-SpaceSize $Offer.Used) it holds (the rest is its filesystem's records of the files runs made, which no " +
        'trim frees)' + $(if ($Why) { " ($Why)" } else { '' }) + '; Run-Regression.cmd -Clean gives ' +
        "$(Format-SpaceSize $Offer.Residue) back by making the disk anew, after asking, when Docker holds nothing but " +
        "the framework's (Docker Desktop and WSL stop for a minute or two)")
}

# Test-SpaceRenewSafe DISTRO LINUX_STATE: $null when Docker Desktop's disk may be made anew now, else why not: when the
# one-time set-up may stop Docker Desktop (Test-SpaceSetupSafe), and besides, Docker holds nothing at all (space.sh
# check's held: no container, image, volume, network of its own, build cache or swarm, the framework's included: -Clean's own
# removals come first) and its disk's data folder next to nothing ($SpaceRenewDataMaxKb).
function Test-SpaceRenewSafe([string] $Distro, [string] $LinuxState) {
    $why = Test-SpaceSetupSafe -Distro $Distro -LinuxState $LinuxState
    if ($why) { return $why }
    $c = Invoke-SpaceCheck $Distro $LinuxState
    if (-not $c.ContainsKey('held')) { return "what Docker holds couldn't be told (space.sh check)" }
    if ($c['held']) { return "Docker Desktop holds $($c['held']), which a new disk wouldn't have" }
    $kb = Get-SpaceDockerDataKb
    if ($null -eq $kb) { return "what Docker Desktop keeps in its disk couldn't be measured" }
    if ($kb -gt $script:SpaceRenewDataMaxKb) {
        return "Docker Desktop keeps $(Format-SpaceSize ($kb * 1KB)) in its disk's data folder, which a new disk wouldn't have"
    }
    return $null
}

# Confirm-SpaceRenew DISTRO OFFER: -Clean's question before Docker Desktop's disk is made anew, after saying why and
# what that closes. $true for yes, $false for no, $null when this window takes no input (it isn't asked: nothing stops).
function Confirm-SpaceRenew([string] $Distro, [hashtable] $Offer) {
    Write-SpaceLine ("Docker Desktop's disk takes $(Format-SpaceSize $Offer.OnDisk) on its drive for the " +
        "$(Format-SpaceSize $Offer.Used) it holds: the rest is its filesystem's records of the files runs made, which no " +
        "trim frees. Docker holds nothing now, so a new disk gives $(Format-SpaceSize $Offer.Residue) back: Docker Desktop " +
        "makes it as it starts, as its own Clean / Purge data does. Docker Desktop and WSL stop twice for it (the new disk " +
        "is made sparse too), a minute or two in all, and everything open in WSL closes: terminals and editors on " +
        "$Distro, and anything running in it.")
    return (Read-SpaceStopAnswer $Distro)
}

# Invoke-SpaceRenew DISTRO DISKS STATE LINUX_STATE: Docker Desktop's disk made anew (-Clean, once asked). With Docker
# Desktop stopped and WSL shut down, its file is moved aside (docker_data.vhdx.gitberth-old), and Docker Desktop,
# started again, makes a new one; once docker info answers on it, the old file is deleted. If Docker Desktop doesn't
# come back with a new disk, the old one is put back. The new disk isn't sparse: the one-time set-up follows at once
# (stopped once more, compacted, made sparse). The set-up's mutex, watchdog and state; only when Test-SpaceRenewSafe
# finds it safe, checked again here. Returns @{ Renew = "done ...", "skipped: why" or "failed: why"; Setup = the
# set-up's line, or '' }.
function Invoke-SpaceRenew {
    param([string] $Distro, [object[]] $DiskList, [string] $State, [string] $LinuxState)
    $mutex = New-Object Threading.Mutex($false, $script:SpaceSetupMutexName)
    try { $mine = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $mine = $true }
    if (-not $mine) {
        $mutex.Dispose()
        return @{ Renew = 'skipped: another window is stopping Docker Desktop now'; Setup = '' }
    }
    try {
        return (Invoke-SpaceRenewHeld -Distro $Distro -DiskList $DiskList -State $State -LinuxState $LinuxState)
    } finally {
        $mutex.ReleaseMutex()
        $mutex.Dispose()
    }
}

# Invoke-SpaceRenewHeld: Invoke-SpaceRenew's work, with its mutex held.
function Invoke-SpaceRenewHeld {
    param([string] $Distro, [object[]] $DiskList, [string] $State, [string] $LinuxState)
    $why = Test-SpaceRenewSafe -Distro $Distro -LinuxState $LinuxState
    $path = [string] (@($DiskList | Where-Object { $_.Id -eq 'docker' }) | Select-Object -First 1).Path
    $old = "$path.gitberth-old"
    if (-not $why -and -not $path) { $why = "Docker Desktop's disk wasn't found" }
    if (-not $why -and (Test-Path -LiteralPath $old)) { $why = "an old disk of Docker Desktop's is still aside ($old)" }
    $cli = Get-SpaceDockerCli
    if (-not $why -and -not (Start-SpaceWatchdog $cli)) {
        $why = "its watchdog, which starts Docker Desktop again if this window is closed midway, didn't start"
    }
    # Once more just before Docker Desktop stops: anything put in Docker while the watchdog started (up to a minute) would
    # go with the old disk. A watchdog started already does nothing once this lets go of the mutex.
    if (-not $why) { $why = Test-SpaceRenewSafe -Distro $Distro -LinuxState $LinuxState }
    if ($why) {
        Write-SpaceLine "Docker Desktop's disk not made anew: $why; the next -Clean tries again" 'Yellow'
        return @{ Renew = "skipped: $why"; Setup = '' }
    }
    $before = Measure-Space $DiskList
    Write-SpaceLine ("a new disk for Docker Desktop: Docker Desktop and WSL stop (anything open in $Distro closes), its " +
        'disk is moved aside, and Docker Desktop makes a new one as it starts. Leave this window open until it has ended.')
    Set-SpaceSetupState $State 'running' "a new disk for Docker Desktop, started $(Get-Date -Format 'yyyy-MM-dd HH:mm')"
    $started = Get-Date
    $notes = New-Object Collections.Generic.List[string]
    $moved = $false
    try {
        Write-SpaceLine 'stopping Docker Desktop (docker desktop stop), then WSL (wsl --shutdown)'
        & $cli desktop stop --timeout 300 | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "docker desktop stop answered $LASTEXITCODE" }
        Invoke-SpaceWsl @('--shutdown') | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "wsl --shutdown answered $LASTEXITCODE" }
        Write-SpaceLine "moving Docker Desktop's disk aside ($(Split-Path -Leaf $old))"
        $last = ''
        for ($i = 0; $i -lt 15 -and -not $moved; $i++) {
            try { [IO.File]::Move($path, $old); $moved = $true } catch { $last = $_.Exception.Message; Start-Sleep -Seconds 2 }
        }
        if (-not $moved) { throw "its file couldn't be moved aside ($last)" }
    } catch {
        $notes.Add([string] $_.Exception.Message)
    }
    # Started again either way (the start of a running Docker Desktop returns at once); with its file aside, it makes a
    # new disk.
    $back = Start-SpaceDocker $Distro
    $ok = $false
    if ($moved) {
        if ($back -and (Test-Path -LiteralPath $path)) {
            $ok = $true
            try {
                Remove-Item -LiteralPath $old -Force -ErrorAction Stop
            } catch {
                $notes.Add("the old disk couldn't be deleted ($($_.Exception.Message)); the next launch tries again")
            }
        } else {
            $notes.Add("Docker Desktop didn't come back with a new disk, so the old one was put back")
            & $cli desktop stop --timeout 300 | Out-Host
            Invoke-SpaceWsl @('--shutdown') | Out-Host
            try {
                if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force -ErrorAction Stop }
                [IO.File]::Move($old, $path)
            } catch {
                $notes.Add("putting it back failed ($($_.Exception.Message)); the next launch tries again")
            }
            $back = Start-SpaceDocker $Distro
        }
    }
    if (-not $back) {
        $ok = $false
        $notes.Add("Docker Desktop didn't answer within 10 minutes of starting: start it from the Start menu")
    }
    Set-SpaceSetupState $State $(if ($ok) { 'done' } else { 'failed' }) ($notes -join '; ')
    $took = ((Get-Date) - $started).TotalMinutes
    $after = Measure-Space $DiskList
    $sizes = "Docker Desktop's disk {0} -> {1} on disk" -f (Format-SpaceSize $before.Disks['docker'].OnDisk),
        (Format-SpaceSize $after.Disks['docker'].OnDisk)
    $when = [string]::Format([Globalization.CultureInfo]::InvariantCulture,
        '{0:yyyy-MM-dd HH:mm}, {1:F1} min with Docker Desktop and WSL stopped', $started, $took)
    $line = if ($ok) { "done $($when): $sizes" } else { "failed ($when): $($notes -join '; ') ($sizes)" }
    if ($ok -and $notes.Count) { $line += " ($($notes -join '; '))" }
    Write-SpaceLine "a new disk for Docker Desktop: $line" $(if ($ok) { '' } else { 'Yellow' })
    $setup = ''
    if ($ok) {
        # The new disk isn't sparse: the one-time set-up for it (and for the distro's, if that's to do) at once.
        $now = Measure-Space $DiskList
        $todo = @(Get-SpaceSetupTodo $DiskList $now)
        if ($todo.Count) {
            $setup = Invoke-SpaceSetupHeld -Distro $Distro -DiskList $DiskList -State $State -LinuxState $LinuxState `
                -Now $now -Todo $todo
        }
    }
    return @{ Renew = $line; Setup = $setup }
}

# ---- the figures

# Write-SpaceRecord: the launcher's figures, appended to a raw/space.txt (key=value, LF, UTF-8 without a BOM).
function Write-SpaceRecord {
    param([string] $Path, [hashtable] $Before, [hashtable] $After, [hashtable] $Trims, [string] $Setup,
        [string] $GivenBack, [string] $Renew)
    $lines = New-Object Collections.Generic.List[string]
    foreach ($x in @($After.Free.Keys | Sort-Object)) {
        if ($Before -and $Before.Free.ContainsKey($x)) { $lines.Add("free_before.$x=$($Before.Free[$x])") }
        $lines.Add("free_after.$x=$($After.Free[$x])")
    }
    foreach ($id in @($After.Disks.Keys | Sort-Object)) {
        $a = $After.Disks[$id]
        $lines.Add("disk.$id.name=$($a.Name)")
        $lines.Add("disk.$id.drive=$($a.Drive)")
        if ($Before -and $Before.Disks.ContainsKey($id) -and $Before.Disks[$id].Exists) {
            $lines.Add("disk.$id.length_before=$($Before.Disks[$id].Length)")
            $lines.Add("disk.$id.ondisk_before=$($Before.Disks[$id].OnDisk)")
        }
        if ($a.Exists) {
            $lines.Add("disk.$id.length_after=$($a.Length)")
            $lines.Add("disk.$id.ondisk_after=$($a.OnDisk)")
            $lines.Add("disk.$id.sparse=$(if ($a.Sparse) { 1 } else { 0 })")
        }
    }
    if ($Trims) {
        foreach ($id in 'distro', 'docker') { if ($Trims.ContainsKey($id)) { $lines.Add("trim.$id=$($Trims[$id])") } }
        if ($Trims.ContainsKey('docker_used')) { $lines.Add("disk.docker.used_kb=$($Trims['docker_used'])") }
    }
    if ($Setup) { $lines.Add("setup=$Setup") }
    if ($Renew) { $lines.Add("renew=$Renew") }
    if ($GivenBack) { $lines.Add("given_back=$GivenBack") }
    [IO.File]::AppendAllText($Path, (($lines -join "`n") + "`n"), (New-Object Text.UTF8Encoding $false))
}

# Show-Space FIGURES [-Clean]: a raw/space.txt's figures (Read-SpaceRecord) as the window's lines: what was given back
# and what's left.
function Show-Space([hashtable] $F, [switch] $Clean) {
    $when = if ($Clean) { 'before -Clean' } else { 'before the run' }
    $drives = @($F.Keys | Where-Object { $_ -like 'free_after.*' } | ForEach-Object { $_.Substring(11) } | Sort-Object)
    foreach ($x in $drives) {
        $a = [int64] $F["free_after.$x"]
        if ($F.ContainsKey("free_before.$x")) {
            $d = $a - [int64] $F["free_before.$x"]
            Write-SpaceLine ("space: {0}: {1} free {2}, {3} after the clean-up ({4}{5})" -f $x,
                (Format-SpaceSize $F["free_before.$x"]), $when, (Format-SpaceSize $a), $(if ($d -ge 0) { '+' } else { '' }),
                (Format-SpaceSize $d))
        } else {
            Write-SpaceLine ("space: {0}: {1} free after the clean-up" -f $x, (Format-SpaceSize $a))
        }
    }
    $used = @{}
    if ($F.ContainsKey('distro.used_kb')) { $used['distro'] = [double] $F['distro.used_kb'] * 1KB }
    if ($F.ContainsKey('disk.docker.used_kb')) { $used['docker'] = [double] $F['disk.docker.used_kb'] * 1KB }
    foreach ($id in 'distro', 'docker') {
        if (-not $F.ContainsKey("disk.$id.ondisk_after")) { continue }
        $t = '{0}: {1} on {2}' -f $F["disk.$id.name"], (Format-SpaceSize $F["disk.$id.ondisk_after"]), $F["disk.$id.drive"]
        $extra = @()
        if ($used.ContainsKey($id)) { $extra += "holds $(Format-SpaceSize $used[$id])" }
        if ($F.ContainsKey("disk.$id.ondisk_before")) { $extra += "$(Format-SpaceSize $F["disk.$id.ondisk_before"]) $when" }
        if ($extra.Count) { $t += " ($($extra -join '; '))" }
        $t += $(if ($F["disk.$id.sparse"] -eq '1') { ', sparse' } else { ', not sparse yet' })
        Write-SpaceLine "space: $t"
    }
    if ($F.ContainsKey('reports.count')) {
        $t = '{0} report folder(s), {1}' -f $F['reports.count'], (Format-SpaceSize ([double] $F['reports.kb'] * 1KB))
        if ($F.ContainsKey('reports.keep')) {
            $t += " (the newest $($F['reports.keep']) stay"
            if ([int] $F['reports.pruned'] -gt 0) {
                $t += "; $($F['reports.pruned']) older deleted, $(Format-SpaceSize ([double] $F['reports.pruned_kb'] * 1KB))"
            }
            $t += ')'
        }
        if ($F.ContainsKey('cache.kb')) { $t += "; caches $(Format-SpaceSize ([double] $F['cache.kb'] * 1KB))" }
        if ($F.ContainsKey('tree.kb')) { $t += "; the tree's copy $(Format-SpaceSize ([double] $F['tree.kb'] * 1KB))" }
        Write-SpaceLine "space: $t"
    }
    foreach ($id in 'distro', 'docker') {
        $t = [string] $F["trim.$id"]
        if ($t -and $t -ne 'ok') { Write-SpaceLine "space: $($F["disk.$id.name"]) not trimmed: $t" 'Yellow' }
    }
    $kept = 0.0
    foreach ($k in @($F.Keys | Where-Object { $_ -like 'rigcache.kept.*' })) { $kept += [double] $F[$k] }
    if ($kept -gt 0) {
        Write-SpaceLine ("space: kept for the next run: $(Format-SpaceSize $kept) of the rigs' images and build cache, and " +
            "the framework's images (-Clean gives it back; a run without -KeepCache keeps none)")
    }
    if ($F['given_back']) { Write-SpaceLine "space: nothing given back: $($F['given_back'])" }
    if ([string] $F['setup'] -like 'pending*') { Write-SpaceLine "space: one-time set-up $($F['setup'])" 'Yellow' }
    $renew = [string] $F['renew']
    if ($renew) { Write-SpaceLine "space: a new disk for Docker Desktop: $renew" $(if ($renew -like 'done*') { '' } else { 'Yellow' }) }
}

# ---- the two flows the launcher runs

# Complete-RunSpace: after a run (regression.sh has deleted the old report folders and recorded its sizes): both disks
# trimmed, the figures measured, added to the run's raw/space.txt and put in its report (build_report.py space), and
# shown. A run never does the one-time set-up (it would stop Docker Desktop and WSL, and what else is open in them,
# with nobody asked): while a disk isn't sparse, it says the set-up is pending (-Clean does it, after asking). With
# -Keep, nothing is given back; the figures are recorded.
function Complete-RunSpace {
    param([string] $Distro, [string] $State, [string] $LinuxState, [string] $LinuxTree, [string] $Run,
        [string] $WinRun, [object[]] $DiskList, [hashtable] $Before, [switch] $Keep)
    $trims = $null
    $setup = ''
    $givenBack = ''
    if ($Keep) {
        $givenBack = '-Keep (the rigs and the images the run pulled stay; no report folder deleted, no disk trimmed)'
    } else {
        $trims = Invoke-SpaceTrim $Distro
    }
    $after = Measure-Space $DiskList
    $renew = ''
    if (-not $Keep) {
        $todo = @(Get-SpaceSetupTodo $DiskList $after)
        $setup = if ($todo.Count) { Get-SpacePendingLine $todo } else { 'not needed (the disks are sparse)' }
        # What the trims can't give back (Docker Desktop's filesystem's own records): -Clean's, after asking.
        $offer = Get-SpaceRenewOffer $after $trims
        if ($offer) { $renew = Get-SpaceRenewPendingLine $offer }
    }
    $record = Join-Path $WinRun 'raw\space.txt'
    try {
        Write-SpaceRecord -Path $record -Before $Before -After $after -Trims $trims -Setup $setup -GivenBack $givenBack `
            -Renew $renew
    } catch {
        Write-SpaceLine "the figures couldn't be added to $record ($($_.Exception.Message))" 'Yellow'
        return
    }
    & wsl.exe -d $Distro --exec python3 "$LinuxTree/tests/regression/build_report.py" space $Run | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Write-SpaceLine "the report's Space rows couldn't be brought up to date (build_report.py space: exit code $LASTEXITCODE)" 'Yellow'
    }
    Show-Space (Read-SpaceRecord $record)
}

# Test-SpaceOwnPath PATH LINUX_HOME: a path inside the framework's two folders in the distro (never one of them).
function Test-SpaceOwnPath([string] $Path, [string] $LinuxHome, [string] $Reports) {
    if ($Path -match '(^|/)\.\.?(/|$)') { return $false }
    foreach ($base in "$LinuxHome/gitberth-regression/", "$($Reports.TrimEnd('/'))/") {
        if ($Path.StartsWith($base, [StringComparison]::Ordinal) -and $Path.Length -gt $base.Length) { return $true }
    }
    return $false
}

# Invoke-RegressionClean: Run-Regression.cmd -Clean [-All]. space.sh clean in the distro (it refuses while a run holds
# the lock: exit 2, and nothing else happens); files of root's it couldn't delete ("left: PATH", inside the framework's
# folders only) deleted as the distro's root; both disks trimmed; a new disk for Docker Desktop when it takes far more
# than it holds (Get-SpaceRenewOffer), it's safe (Test-SpaceRenewSafe: Docker holds nothing) and the answer to
# Confirm-SpaceRenew's question is yes; the one-time set-up when a disk isn't sparse yet, it's safe (Test-SpaceSetupSafe)
# and the answer to Confirm-SpaceSetup's question is yes (neither asked, nor done, when this window takes no input); the
# figures shown. Returns the exit code: 0, 1 (something couldn't go) or 2.
function Invoke-RegressionClean {
    param([string] $Distro, [string] $State, [string] $LinuxState, [string] $LinuxHome, [string] $Reports,
        [int] $KeepReports, [switch] $All)
    $diskList = @(Get-SpaceDisks $Distro)
    $before = Measure-Space $diskList
    $record = Join-Path $State 'clean-space.txt'
    $opts = @('clean', '--reports', $Reports, '--state', $LinuxState, '--keep-reports', "$KeepReports", '--record',
        "$LinuxState/clean-space.txt.new")
    if ($All) { $opts += '--all' }
    $out = @()
    & wsl.exe -d $Distro --exec sh "$LinuxState/space.sh" @opts | Tee-Object -Variable out | Out-Host
    $rc = $LASTEXITCODE
    if ($rc -eq 2) { return 2 }
    Remove-Item -LiteralPath $record -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath "$record.new") { Move-Item -LiteralPath "$record.new" $record -Force }
    foreach ($line in @($out)) {
        if ([string] $line -notmatch '^left: (/.+)$') { continue }
        $p = $Matches[1]
        if (-not (Test-SpaceOwnPath $p $LinuxHome $Reports)) {
            Write-SpaceLine "not deleting $p as root: it isn't inside the framework's folders" 'Yellow'
            continue
        }
        & wsl.exe -d $Distro -u root --exec rm -rf -- $p | Out-Host
        if ($LASTEXITCODE -eq 0) { Write-SpaceLine "deleted $p as the distro's root (a container had written files of root's in it)" }
    }
    $trims = Invoke-SpaceTrim $Distro
    # What the trims can't give back (Docker Desktop's filesystem's own records): a new disk, when Docker holds nothing
    # (Test-SpaceRenewSafe) and the answer is yes. Its one-time set-up follows at once (Setup).
    $renew = ''
    $setup = ''
    $offer = Get-SpaceRenewOffer (Measure-Space $diskList) $trims
    if ($offer) {
        $why = Test-SpaceRenewSafe -Distro $Distro -LinuxState $LinuxState
        if ($why) {
            $renew = Get-SpaceRenewPendingLine $offer $why
            Write-SpaceLine "Docker Desktop's disk not made anew: $why; the next -Clean tries again" 'Yellow'
        } else {
            $yes = Confirm-SpaceRenew $Distro $offer
            if ($yes) {
                $r = Invoke-SpaceRenew -Distro $Distro -DiskList $diskList -State $State -LinuxState $LinuxState
                $renew = $r.Renew
                $setup = $r.Setup
            } elseif ($null -eq $yes) {
                $renew = Get-SpaceRenewPendingLine $offer 'not asked: this window takes no input; start -Clean in a console window'
            } else {
                $renew = Get-SpaceRenewPendingLine $offer 'the answer was no'
            }
        }
    }
    $todo = @(Get-SpaceSetupTodo $diskList (Measure-Space $diskList))
    if (-not $setup) { $setup = 'not needed (the disks are sparse)' }
    if ($todo.Count -and $setup -notlike 'done*' -and $setup -notlike 'failed*') {
        $why = Test-SpaceSetupSafe -Distro $Distro -LinuxState $LinuxState
        if ($why) {
            $setup = "skipped: $why"
            Write-SpaceLine "one-time set-up skipped: $why; the next -Clean tries again" 'Yellow'
        } else {
            $yes = Confirm-SpaceSetup $Distro (@($todo | ForEach-Object { $_.Name }) -join ' and ')
            if ($yes) {
                $setup = Invoke-SpaceSetup -Distro $Distro -DiskList $diskList -State $State -LinuxState $LinuxState
            } elseif ($null -eq $yes) {
                $setup = Get-SpacePendingLine $todo 'not asked: this window takes no input; start -Clean in a console window'
            } else {
                $setup = Get-SpacePendingLine $todo 'the answer was no'
            }
        }
    }
    if ($setup -like 'done*' -or $renew -like 'done*') { $trims = Invoke-SpaceTrim $Distro }
    $after = Measure-Space $diskList
    Write-SpaceRecord -Path $record -Before $before -After $after -Trims $trims -Setup $setup -Renew $renew
    Show-Space (Read-SpaceRecord $record) -Clean
    return $rc
}
