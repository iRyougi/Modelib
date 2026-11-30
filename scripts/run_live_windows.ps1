#Requires -Version 7.2
<#
Isolated Windows launcher for a copied Slay the Spire 2 (v0.114.0) game directory.
Windows counterpart of run_live_macos.sh: same subcommands, same isolation rules.

- Never touches the Steam installation or the real %APPDATA%\SlayTheSpire2 user data.
- The game resolves user:// under %APPDATA%; the launcher points APPDATA (and LOCALAPPDATA/HOME)
  at <live root>\home, so every save lands in <live root>\home\SlayTheSpire2\...
- Every path that could be created, written or deleted is resolved segment by segment (symlinks and
  junctions expanded before '..' is applied) and must stay strictly inside
  %USERPROFILE%\.local\share\sls2\live; the trusted root itself must contain no link at all.
  Any I/O or permission error fails closed.

Usage: pwsh -NoProfile -File modelib/scripts/run_live_windows.ps1 {install|init-start-profile|start|stop|status}
#>
param(
    [Parameter(Position = 0)]
    [string]$Command = 'start'
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
# play_live.py decodes launcher output as UTF-8 (paths may contain non-ASCII user names).
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

if (-not $IsWindows) {
    [Console]::Error.WriteLine('ERROR: run_live_windows.ps1 only supports Windows.')
    exit 1
}

# Pre-rename variables (LiveBridge -> Modelib) fail closed instead of being silently ignored.
$LegacyEnv = @(Get-ChildItem Env: | Where-Object { $_.Name -like 'ADPORT_LIVE_*' -or $_.Name -eq 'ADPORT_PUBLIC_ENGINE' } | Sort-Object Name | ForEach-Object {
    $old = $_.Name
    $new = switch ($old) {
        'ADPORT_LIVE_CATALOG_DIR' { 'MODELIB_AD_CATALOG_DIR' }
        'ADPORT_PUBLIC_ENGINE' { '(none: unset it, the encoder is vendored)' }
        default { 'MODELIB_' + $old.Substring('ADPORT_LIVE_'.Length) }
    }
    "$old -> $new"
})
if ($LegacyEnv.Count -gt 0) {
    [Console]::Error.WriteLine("ERROR: pre-rename environment variables are set (LiveBridge is now Modelib); use the new names (unset the old ones, e.g. Remove-Item Env:NAME): $($LegacyEnv -join '; ')")
    exit 1
}

# ---------------------------------------------------------------------------------------------
# Layout
# ---------------------------------------------------------------------------------------------
$ProfileDir = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
$TrustedLiveRoot = Join-Path $ProfileDir '.local\share\sls2\live'

$LiveRoot = if ($env:MODELIB_ROOT) { $env:MODELIB_ROOT } else { $TrustedLiveRoot }
$IsolatedHome = Join-Path $LiveRoot 'home'
$IsolatedLocalAppData = Join-Path $IsolatedHome 'LocalAppData'
$StartProfileDir = Join-Path $LiveRoot 'start-profile'
$StartProfileProgress = Join-Path $StartProfileDir 'progress.save'
$GameDir = if ($env:MODELIB_APP) { $env:MODELIB_APP } else { Join-Path $LiveRoot 'v0.114.0\SlayTheSpire2' }
$ExecBin = Join-Path $GameDir 'SlayTheSpire2.exe'
$ReleaseInfo = Join-Path $GameDir 'release_info.json'
$ModDir = Join-Path $GameDir 'mods\Modelib'
$PidFile = Join-Path $LiveRoot 'live_client.pid'
$LogDir = Join-Path $LiveRoot 'logs'
$LatestLogPointer = Join-Path $LogDir 'latest-log.txt'
$Port = if ($env:MODELIB_PORT) { $env:MODELIB_PORT } else { '8765' }
$Resolution = if ($env:MODELIB_RESOLUTION) { $env:MODELIB_RESOLUTION } else { '1280x720' }
$CatalogDir = if ($env:MODELIB_AD_CATALOG_DIR) { $env:MODELIB_AD_CATALOG_DIR } else {
    Join-Path $ProfileDir 'workspace\sts2-ai-artifacts\alphadefect-public\game-v0.114.0\engine\catalog'
}
$PythonExe = if ($env:MODELIB_PYTHON) { $env:MODELIB_PYTHON } else { 'python' }

$UserRoot = Join-Path $IsolatedHome 'SlayTheSpire2'
$AcctDir = Join-Path $UserRoot 'default\1'
$SettingsFile = Join-Path $AcctDir 'settings.save'
$ProfileSavesDir = Join-Path $AcctDir 'modded\profile1\saves'
$PrefsFile = Join-Path $ProfileSavesDir 'prefs.save'
$ProgressFile = Join-Path $ProfileSavesDir 'progress.save'
$CurrentRunFile = Join-Path $ProfileSavesDir 'current_run.save'
$HistoryDir = Join-Path $ProfileSavesDir 'history'
$HistoryProbeFile = Join-Path $HistoryDir '.isolation_probe'

$ScriptDir = $PSScriptRoot
$BuildOut = Join-Path $ScriptDir '..\src\Modelib\bin\Release\net9.0'
$LegacyModDir = Join-Path $GameDir 'mods\LiveBridge'

function Get-SaveVariants([string]$Base) {
    return @($Base, "$Base.tmp", "$Base.backup", "$Base.backup.tmp")
}

function Fail([string]$Message) {
    [Console]::Error.WriteLine("ERROR: $Message")
    exit 1
}

# ---------------------------------------------------------------------------------------------
# Physical path resolution (Windows rules; mirrors src/Modelib/IsolationGuard.cs)
# ---------------------------------------------------------------------------------------------
$Cmp = [StringComparison]::OrdinalIgnoreCase
$InvalidSegmentChars = [char[]]@(':', '<', '>', '"', '|', '?', '*')

function Test-DriveAbsolute([string]$Path) {
    return $Path.Length -ge 3 -and [char]::IsAsciiLetter($Path[0]) -and $Path[1] -eq ':' -and ($Path[2] -eq '\' -or $Path[2] -eq '/')
}

function Assert-SafeSegment([string]$Seg, [string]$Raw) {
    if ($Seg -eq '..') { return }
    if ($Seg.IndexOfAny($InvalidSegmentChars) -ge 0 -or $Seg.EndsWith('.') -or $Seg.EndsWith(' ')) {
        throw "unsafe path segment '$Seg' in '$Raw'"
    }
    # 8.3 short-name aliases and reserved device names are refused (same rules as IsolationGuard.cs).
    if ($Seg -match '~\d' -or $Seg -match '^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9]|CONIN\$|CONOUT\$)(\..*)?$') {
        throw "unsafe path segment '$Seg' in '$Raw'"
    }
}

function Get-ParentOf([string]$Current, [string]$Root) {
    if ($Current.Length -le $Root.Length) { return $Root }
    $t = $Current.TrimEnd('/')
    $i = $t.LastIndexOf('/')
    if ($i -lt $Root.Length) { return $Root }
    return $t.Substring(0, $i)
}

function Join-Segment([string]$Current, [string]$Seg) {
    if ($Current.EndsWith('/')) { return $Current + $Seg }
    return "$Current/$Seg"
}

# Returns $null when the entry does not exist, otherwise @{ Link = <target or $null> }.
function Get-EntryInfo([string]$Candidate) {
    try {
        $attrs = [System.IO.File]::GetAttributes($Candidate)
    }
    catch [System.IO.FileNotFoundException], [System.IO.DirectoryNotFoundException] {
        return $null
    }
    catch {
        throw "cannot inspect '$Candidate': $($_.Exception.Message)"
    }
    $link = $null
    if ($attrs -band [System.IO.FileAttributes]::ReparsePoint) {
        $info = if ($attrs -band [System.IO.FileAttributes]::Directory) {
            [System.IO.DirectoryInfo]::new($Candidate)
        } else {
            [System.IO.FileInfo]::new($Candidate)
        }
        try { $link = $info.LinkTarget } catch { throw "cannot read link '$Candidate': $($_.Exception.Message)" }
    }
    return @{ Link = $link }
}

function Resolve-LinkTargetPath([string]$Target, [string]$Current, [string]$Root) {
    $t = $Target
    # After a device prefix only a drive-absolute path is accepted (\??\UNC\..., \??\Volume{GUID}\... are refused).
    foreach ($prefix in @('\??\', '\\?\', '\\.\')) {
        if ($t.StartsWith($prefix, [StringComparison]::Ordinal)) {
            $t = $t.Substring($prefix.Length)
            if (-not (Test-DriveAbsolute $t)) { throw "link points to a non-drive device path: '$Target'" }
            break
        }
    }
    if ($t.StartsWith('\\') -or $t.StartsWith('//')) { throw "link points to a network/device path: '$Target'" }
    if (Test-DriveAbsolute $t) { return $t }
    if ($t.Length -ge 2 -and $t[1] -eq ':') { throw "link points to a drive-relative path: '$Target'" }
    $rel = $t.Replace('\', '/')
    if ($rel.StartsWith('/')) { return $Root + $rel.TrimStart('/') }
    return Join-Segment $Current $rel
}

function Resolve-Physical([string]$Raw, [bool]$AllowFinalLink = $false, [bool]$DisallowAnyLink = $false, [int]$Depth = 0) {
    if ($Depth -gt 40) { throw "symlink loop while resolving '$Raw'" }
    if ([string]::IsNullOrEmpty($Raw) -or -not (Test-DriveAbsolute $Raw)) { throw "path must be drive-absolute: '$Raw'" }
    if ($Raw.Contains([char]0)) { throw "path contains NUL: '$Raw'" }
    $p = $Raw.Replace('\', '/')
    $root = [char]::ToUpperInvariant($p[0]) + ':/'
    $segs = @($p.Substring(3).Split('/', [StringSplitOptions]::RemoveEmptyEntries))
    $cur = $root
    $tail = $false
    for ($i = 0; $i -lt $segs.Count; $i++) {
        $seg = $segs[$i]
        $isLast = $i -eq $segs.Count - 1
        if ($seg -eq '.') { continue }
        Assert-SafeSegment $seg $Raw
        if ($seg -eq '..') {
            if ($tail) { throw "refusing '..' after non-existent path component in '$Raw'" }
            $cur = Get-ParentOf $cur $root
            continue
        }
        $cand = Join-Segment $cur $seg
        if ($tail) { $cur = $cand; continue }
        $entry = Get-EntryInfo $cand
        if ($null -eq $entry) { $tail = $true; $cur = $cand; continue }
        if ($null -ne $entry.Link) {
            if ($DisallowAnyLink) { throw "path contains a link: '$cand'" }
            if ($AllowFinalLink -and $isLast) { $cur = $cand; continue }
            $next = Resolve-LinkTargetPath $entry.Link $cur $root
            $cur = Resolve-Physical $next $false $false ($Depth + 1)
            continue
        }
        $cur = $cand
    }
    if ($cur.Length -gt $root.Length) { return $cur.TrimEnd('/') }
    return $root
}

function Get-ParentRaw([string]$Raw) {
    $p = $Raw.Replace('\', '/').TrimEnd('/')
    if ($p.Length -le 3) { throw "path has no parent directory: '$Raw'" }
    $i = $p.LastIndexOf('/')
    if ($i -lt 3) { return $p.Substring(0, 3) }
    return $p.Substring(0, $i)
}

function Test-StrictlyInside([string]$Phys, [string]$Prefix) {
    return $Phys.StartsWith($Prefix, $Cmp) -and $Phys.Length -gt $Prefix.Length
}

# Verify EVERY path that could be created, written or deleted resolves inside the trusted root
# BEFORE touching the filesystem. Extra paths may be passed as arguments.
function Assert-IsolatedTargets([string[]]$Extra = @()) {
    try {
        $expected = $TrustedLiveRoot.Replace('\', '/').TrimEnd('/')
        $trusted = Resolve-Physical $TrustedLiveRoot $false $true
        if (-not [string]::Equals($trusted, $expected, $Cmp)) {
            throw "trusted live root resolves elsewhere: '$TrustedLiveRoot' -> '$trusted'"
        }
        if (-not [System.IO.Directory]::Exists($trusted)) {
            throw "trusted live root directory missing: '$TrustedLiveRoot' (create it first)"
        }
        $liveRootPhys = Resolve-Physical $LiveRoot
        $prefix = $trusted + '/'
        if (-not ([string]::Equals($liveRootPhys, $trusted, $Cmp) -or (Test-StrictlyInside $liveRootPhys $prefix))) {
            throw "target root '$LiveRoot' resolves to '$liveRootPhys', outside trusted root '$trusted'"
        }

        $targets = @(
            $IsolatedHome, $IsolatedLocalAppData, $StartProfileDir, $StartProfileProgress, $GameDir, $ExecBin, $ModDir,
            (Join-Path $ModDir 'Modelib.dll'), (Join-Path $ModDir 'Modelib.json'),
            $LegacyModDir, (Join-Path $LegacyModDir 'LiveBridge.dll'), (Join-Path $LegacyModDir 'LiveBridge.json'),
            $PidFile, $LogDir, $LatestLogPointer, $UserRoot, $AcctDir, $ProfileSavesDir, $HistoryDir, $HistoryProbeFile
        )
        $targets += Get-SaveVariants $SettingsFile
        $targets += Get-SaveVariants $PrefsFile
        $targets += Get-SaveVariants $ProgressFile
        $targets += Get-SaveVariants $CurrentRunFile
        $targets += $Extra

        foreach ($raw in $targets) {
            if ([string]::IsNullOrEmpty($raw)) { continue }
            $self = Resolve-Physical $raw $true
            $target = Resolve-Physical $raw
            $parent = Resolve-Physical (Get-ParentRaw $raw)
            foreach ($pair in @(@('entry', $self), @('resolved target', $target))) {
                if (-not (Test-StrictlyInside $pair[1] $prefix)) {
                    throw "$($pair[0]) of '$raw' resolves to '$($pair[1])', outside trusted root '$trusted'"
                }
            }
            if (-not ([string]::Equals($parent, $trusted, $Cmp) -or (Test-StrictlyInside $parent $prefix))) {
                throw "parent of '$raw' resolves to '$parent', outside trusted root '$trusted'"
            }
        }
    }
    catch {
        Fail $_.Exception.Message
    }
}

# ---------------------------------------------------------------------------------------------
# Process identification: full executable path (case-insensitive) + start time; never by name alone.
# ---------------------------------------------------------------------------------------------
function Get-ExecPhysical {
    if (-not [System.IO.File]::Exists($ExecBin)) { return $null }
    return (Resolve-Physical $ExecBin).Replace('/', '\')
}

function Get-StartStamp([System.Diagnostics.Process]$Proc) {
    return $Proc.StartTime.ToUniversalTime().Ticks.ToString([Globalization.CultureInfo]::InvariantCulture)
}

function Get-IsolatedProcesses {
    $exec = Get-ExecPhysical
    if ($null -eq $exec) { return @() }
    $name = [System.IO.Path]::GetFileNameWithoutExtension($exec)
    $result = @()
    foreach ($p in @(Get-Process -Name $name -ErrorAction SilentlyContinue)) {
        $path = $null
        # Processes of other users throw on .Path; they can never be ours.
        try { $path = $p.Path } catch { $path = $null }
        if ($path -and [string]::Equals([System.IO.Path]::GetFullPath($path), $exec, $Cmp)) { $result += $p }
    }
    return $result
}

function Test-PidMatchesIsolated([int]$ProcessId, [string]$ExpectedStamp) {
    foreach ($p in Get-IsolatedProcesses) {
        if ($p.Id -ne $ProcessId) { continue }
        if ([string]::IsNullOrEmpty($ExpectedStamp)) { return $true }
        return (Get-StartStamp $p) -eq $ExpectedStamp
    }
    return $false
}

function Read-PidRecord {
    if (-not [System.IO.File]::Exists($PidFile)) { return $null }
    $parts = ([System.IO.File]::ReadAllText($PidFile)).Trim().Split("`t")
    $procId = 0
    if (-not [int]::TryParse($parts[0], [ref]$procId)) { return @{ Pid = 0; Stamp = '' } }
    $stamp = if ($parts.Count -gt 1) { $parts[1] } else { '' }
    return @{ Pid = $procId; Stamp = $stamp }
}

function Stop-VerifiedProcess([System.Diagnostics.Process]$Proc) {
    try {
        if ($Proc.HasExited) { return }
        $null = $Proc.CloseMainWindow()
        if ($Proc.WaitForExit(10000)) { return }
        if (Test-PidMatchesIsolated $Proc.Id (Get-StartStamp $Proc)) {
            $Proc.Kill()
            $null = $Proc.WaitForExit(5000)
        }
    }
    catch [System.InvalidOperationException] {
        # fail-open: the process exited between the check and the signal; nothing left to stop.
    }
}

# ---------------------------------------------------------------------------------------------
# Disk preparation
# ---------------------------------------------------------------------------------------------
function Assert-IsolatedGameExists {
    Assert-IsolatedTargets
    if (-not [System.IO.Directory]::Exists($GameDir)) { Fail "isolated game directory not found: $GameDir" }
    if (-not [System.IO.File]::Exists($ExecBin)) { Fail "isolated game executable not found: $ExecBin" }
    if (-not [System.IO.File]::Exists($ReleaseInfo)) { Fail "release_info.json missing: $ReleaseInfo" }
}

function Write-Utf8NoBom([string]$Path, [string]$Text) {
    [System.IO.File]::WriteAllText($Path, $Text, [System.Text.UTF8Encoding]::new($false))
}

# Pre-write upload_data=false into isolated prefs.save so telemetry upload is disabled on disk before game boot.
function Set-PrefsUploadDisabled {
    Assert-IsolatedTargets
    $null = New-Item -ItemType Directory -Force -Path $ProfileSavesDir
    $data = [ordered]@{
        bestiary_actions_preferred = $true
        fast_mode                  = 'normal'
        keyboard_mode              = $false
        long_press                 = $false
        mute_in_background         = $true
        phobia_mode                = $false
        schema_version             = 2
        screenshake                = 2
        show_card_indices          = $false
        show_mp_drawings           = $true
        show_run_timer             = $false
        text_effects_enabled       = $true
        upload_data                = $false
    }
    $needWrite = $true
    if ([System.IO.File]::Exists($PrefsFile)) {
        try {
            $loaded = [System.IO.File]::ReadAllText($PrefsFile) | ConvertFrom-Json -AsHashtable
        }
        catch {
            Fail "failed reading isolated prefs.save at '$PrefsFile': $($_.Exception.Message)"
        }
        if ($loaded -isnot [System.Collections.IDictionary]) { Fail "isolated prefs.save at '$PrefsFile' is not a JSON object" }
        $data = [ordered]@{}
        foreach ($k in ($loaded.Keys | Sort-Object)) { $data[$k] = $loaded[$k] }
        if ($loaded.ContainsKey('upload_data') -and $loaded['upload_data'] -is [bool] -and -not $loaded['upload_data']) {
            $needWrite = $false
        }
    }
    $data['upload_data'] = $false
    if ($needWrite) {
        Write-Utf8NoBom $PrefsFile (($data | ConvertTo-Json -Depth 20) + "`n")
    }
}

function Restore-StartProfileOrFail {
    Assert-IsolatedTargets
    if (-not [System.IO.File]::Exists($StartProfileProgress)) {
        Fail "fixed start-profile missing at $StartProfileProgress; refusing to start."
    }
    $null = New-Item -ItemType Directory -Force -Path $ProfileSavesDir, $HistoryDir
    Copy-Item -LiteralPath $StartProfileProgress -Destination $ProgressFile -Force
    $stale = @("$ProgressFile.tmp", "$ProgressFile.backup", "$ProgressFile.backup.tmp") + (Get-SaveVariants $CurrentRunFile)
    foreach ($f in $stale) {
        if ([System.IO.File]::Exists($f)) { Remove-Item -LiteralPath $f -Force }
    }
    Write-Output 'Restored fixed start-profile progress.save into isolated profile1.'
}

# ---------------------------------------------------------------------------------------------
# Subcommands
# ---------------------------------------------------------------------------------------------
function Start-IsolatedClient([bool]$RequireStartProfile = $true) {
    Assert-IsolatedGameExists
    $null = New-Item -ItemType Directory -Force -Path $IsolatedHome, $IsolatedLocalAppData, $LogDir

    $rec = Read-PidRecord
    if ($null -ne $rec) {
        if ($rec.Pid -gt 0 -and (Test-PidMatchesIsolated $rec.Pid $rec.Stamp)) {
            Fail "isolated client already running (PID $($rec.Pid)). Run 'stop' first."
        }
        Remove-Item -LiteralPath $PidFile -Force
    }
    $stray = @(Get-IsolatedProcesses)
    if ($stray.Count -gt 0) {
        Fail "isolated client executable already running (PID: $(($stray | ForEach-Object Id) -join ' ')). Run 'stop' first."
    }

    if ($RequireStartProfile) {
        Restore-StartProfileOrFail
    }
    else {
        Assert-IsolatedTargets
        $null = New-Item -ItemType Directory -Force -Path $ProfileSavesDir, $HistoryDir, $StartProfileDir
    }
    Set-PrefsUploadDisabled

    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $runLog = Join-Path $LogDir "godot-live-$stamp-$PID.log"
    $isolatedTemp = Join-Path $IsolatedHome 'Temp'
    Assert-IsolatedTargets @($runLog, $isolatedTemp)
    $null = New-Item -ItemType Directory -Force -Path $isolatedTemp
    Write-Utf8NoBom $LatestLogPointer ("$runLog`n")

    # The child inherits this script's environment: point every per-user data root at the isolated home
    # and drop Steam launch variables so the copied client never attaches to Steam or the real profile.
    foreach ($v in @('SteamAppId', 'SteamGameId', 'STEAM_CLIENT_CONFIG_FILE', 'SteamOverlayGameId', 'SteamClientLaunch')) {
        Remove-Item -Path "Env:$v" -ErrorAction SilentlyContinue
    }
    $env:APPDATA = $IsolatedHome
    $env:LOCALAPPDATA = $IsolatedLocalAppData
    $env:HOME = $IsolatedHome
    # USERPROFILE is deliberately NOT redirected: with it moved the client hangs before engine init
    # (observed on v0.114.0). Godot/game saves follow APPDATA, which the bridge verifies.
    $env:TEMP = $isolatedTemp
    $env:TMP = $isolatedTemp
    $env:STS2_DEV_WINDOWED = '1'
    $env:STS2_DEV_SKIP = '1'
    $env:MODELIB_PORT = $Port
    $env:MODELIB_EXPECTED_HOME = $IsolatedHome
    $env:MODELIB_AD_CATALOG_DIR = $CatalogDir
    $env:MODELIB_START_PROFILE = $StartProfileProgress
    # The AlphaDefect encoder reads STS2_OBS_NO_FIX113 once per process; it is set only from MODELIB_AD_NO_FIX113.
    switch ("$env:MODELIB_AD_NO_FIX113") {
        '1' { $env:STS2_OBS_NO_FIX113 = '1' }
        { $_ -in @('', '0') } { Remove-Item -Path Env:STS2_OBS_NO_FIX113 -ErrorAction SilentlyContinue }
        default { Fail "MODELIB_AD_NO_FIX113 must be 1, 0 or unset, got '$env:MODELIB_AD_NO_FIX113'" }
    }

    # ShellExecute start: the client inherits this environment but NO handles. A CreateProcess start with
    # redirection (Start-Process -RedirectStandardOutput) hands the caller's stdout pipe to the game, and a
    # caller capturing our output (play_live.py) then blocks until the game exits.
    # Godot output goes to --log-file; the GUI-subsystem client writes nothing useful to stdout.
    $psi = [System.Diagnostics.ProcessStartInfo]::new($ExecBin)
    $psi.UseShellExecute = $true
    $psi.WorkingDirectory = $GameDir
    $psi.Arguments = "--windowed --resolution $Resolution --log-file `"$runLog`" --force-steam=off"
    $proc = [System.Diagnostics.Process]::Start($psi)
    if ($null -eq $proc) { Fail "failed to start isolated client: $ExecBin" }
    $procStamp = Get-StartStamp $proc
    Write-Utf8NoBom $PidFile ("$($proc.Id)`t$procStamp`n")
    Write-Output "Started isolated SlayTheSpire2 (PID $($proc.Id), port $Port, log $runLog)"
}

function Invoke-Stop {
    Assert-IsolatedTargets
    $stoppedAny = $false
    $rec = Read-PidRecord
    if ($null -ne $rec) {
        if ($rec.Pid -gt 0) {
            $match = @(Get-IsolatedProcesses | Where-Object { $_.Id -eq $rec.Pid })
            if ($match.Count -gt 0) {
                if ([string]::IsNullOrEmpty($rec.Stamp) -or (Get-StartStamp $match[0]) -eq $rec.Stamp) {
                    Stop-VerifiedProcess $match[0]
                    Write-Output "Stopped isolated SlayTheSpire2 copy (PID $($rec.Pid))."
                    $stoppedAny = $true
                }
                else {
                    [Console]::Error.WriteLine("WARN: PID $($rec.Pid) does not match recorded start time; refusing to signal it by PID file.")
                }
            }
        }
        Remove-Item -LiteralPath $PidFile -Force
    }
    foreach ($p in @(Get-IsolatedProcesses)) {
        Stop-VerifiedProcess $p
        Write-Output "Stopped isolated SlayTheSpire2 copy (PID $($p.Id))."
        $stoppedAny = $true
    }
    if (-not $stoppedAny) { Write-Output 'No active isolated SlayTheSpire2 process.' }
}

function Invoke-Install {
    Assert-IsolatedGameExists
    $dll = Join-Path $BuildOut 'Modelib.dll'
    $json = Join-Path $BuildOut 'Modelib.json'
    if (-not [System.IO.File]::Exists($dll) -or -not [System.IO.File]::Exists($json)) {
        Fail "build artifacts not found in $BuildOut. Run dotnet build first."
    }
    $null = New-Item -ItemType Directory -Force -Path $ModDir
    Copy-Item -LiteralPath $dll -Destination (Join-Path $ModDir 'Modelib.dll') -Force
    Copy-Item -LiteralPath $json -Destination (Join-Path $ModDir 'Modelib.json') -Force
    $catalogOut = Join-Path $BuildOut 'catalog'
    if (Test-Path -LiteralPath $catalogOut) {
        $null = New-Item -ItemType Directory -Force -Path (Join-Path $ModDir 'catalog')
        Copy-Item -Path (Join-Path $catalogOut '*.txt') -Destination (Join-Path $ModDir 'catalog') -Force
    }
    Write-Output "Installed Modelib mod into $ModDir"
    Remove-LegacyMod

    $null = New-Item -ItemType Directory -Force -Path $AcctDir
    if (-not [System.IO.File]::Exists($SettingsFile)) {
        $settings = @'
{
  "aspect_ratio": "sixteen_by_nine",
  "controller_mapping": {},
  "controller_mapping_type": "default",
  "fps_limit": 60,
  "fullscreen": false,
  "keyboard_mapping": {},
  "keyboard_only_mapping": {},
  "language": "zhs",
  "limit_fps_in_background": false,
  "mod_settings": {
    "mod_list": [
      {
        "id": "Modelib",
        "is_enabled": true,
        "source": "mods_directory"
      }
    ],
    "mods_enabled": true
  },
  "msaa": 2,
  "resize_windows": true,
  "schema_version": 8,
  "seen_ea_disclaimer": true,
  "skip_intro_logo": true,
  "target_display": -1,
  "volume_ambience": 0.0,
  "volume_bgm": 0.0,
  "volume_master": 0.0,
  "volume_sfx": 0.0,
  "vsync": "adaptive",
  "window_position": {
    "X": 40,
    "Y": 60
  },
  "window_size": {
    "X": 1280,
    "Y": 720
  }
}
'@
        Write-Utf8NoBom $SettingsFile ($settings.Replace("`r`n", "`n") + "`n")
        Write-Output "Initialized isolated settings.save (mod consent enabled) at $SettingsFile"
    }
    Update-LegacyModList
    Set-PrefsUploadDisabled
}

# The bridge was called LiveBridge until 2026-11-29: drop its files from the isolated copy (only the two files
# install ever wrote; anything else in that directory fails closed) ...
function Remove-LegacyMod {
    foreach ($f in @((Join-Path $LegacyModDir 'LiveBridge.dll'), (Join-Path $LegacyModDir 'LiveBridge.json'))) {
        if ([System.IO.File]::Exists($f)) { Remove-Item -LiteralPath $f -Force }
    }
    if ([System.IO.Directory]::Exists($LegacyModDir)) {
        if (@(Get-ChildItem -LiteralPath $LegacyModDir -Force).Count -gt 0) {
            Fail "legacy mod directory is not empty, remove it by hand: $LegacyModDir"
        }
        Remove-Item -LiteralPath $LegacyModDir -Force
        Write-Output "Removed legacy LiveBridge mod directory $LegacyModDir"
    }
}

# ... and rename its entry in an existing isolated settings.save (and its .tmp/.backup variants) so the game enables Modelib.
function Update-LegacyModList {
    foreach ($f in (Get-SaveVariants $SettingsFile)) {
        if (-not [System.IO.File]::Exists($f)) { continue }
        $text = [System.IO.File]::ReadAllText($f)
        $hasOld = [regex]::IsMatch($text, '"id"\s*:\s*"LiveBridge"')
        if ($hasOld -and [regex]::IsMatch($text, '"id"\s*:\s*"Modelib"')) {
            Fail "both LiveBridge and Modelib entries are in mod_list, remove the LiveBridge entry by hand: $f"
        }
        $new = [regex]::Replace($text, '"id"\s*:\s*"LiveBridge"', '"id": "Modelib"')
        if ($new -ne $text) {
            Write-Utf8NoBom $f $new
            Write-Output "Renamed mod_list entry LiveBridge -> Modelib in $f"
        }
    }
}

function Invoke-Status {
    Assert-IsolatedTargets
    $rec = Read-PidRecord
    if ($null -ne $rec -and $rec.Pid -gt 0 -and (Test-PidMatchesIsolated $rec.Pid $rec.Stamp)) {
        Write-Output "RUNNING (PID $($rec.Pid))"
        exit 0
    }
    $stray = @(Get-IsolatedProcesses)
    if ($stray.Count -gt 0) {
        Write-Output "RUNNING (PID $(($stray | ForEach-Object Id) -join ' '))"
        exit 0
    }
    Write-Output 'STOPPED'
}

function Invoke-InitStartProfile {
    Assert-IsolatedGameExists
    if (-not [System.IO.File]::Exists((Join-Path $ModDir 'Modelib.dll')) -or -not [System.IO.File]::Exists((Join-Path $ModDir 'Modelib.json'))) {
        Fail "Modelib mod is not installed at $ModDir. Run 'install' first."
    }
    Start-IsolatedClient $false
    $ok = $false
    try {
        & $PythonExe (Join-Path $ScriptDir '..\python\modelib_status.py') --port $Port --wait-menu 45 --op unlock_all --seq 1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "modelib_status.py unlock_all failed (exit $LASTEXITCODE)" }
        Assert-IsolatedTargets
        if (-not [System.IO.File]::Exists($ProgressFile)) {
            throw "unlock_all finished but isolated progress.save was not found at $ProgressFile"
        }
        $null = New-Item -ItemType Directory -Force -Path $StartProfileDir
        Copy-Item -LiteralPath $ProgressFile -Destination $StartProfileProgress -Force
        $ok = $true
    }
    finally {
        Invoke-Stop | Out-Null
    }
    if (-not $ok) { Fail 'init-start-profile failed' }
    Write-Output "Generated fixed full-unlock start-profile at $StartProfileProgress"
}

switch ($Command) {
    'install' { Invoke-Install }
    'init-start-profile' {
        try { Invoke-InitStartProfile } catch { Fail $_.Exception.Message }
    }
    'start' { Start-IsolatedClient $true }
    'stop' { Invoke-Stop }
    'status' { Invoke-Status }
    default {
        [Console]::Error.WriteLine('Usage: run_live_windows.ps1 {install|init-start-profile|start|stop|status}')
        exit 2
    }
}
