<#
.SYNOPSIS
    Brings back the ClubShell agent service after a failed self-update (D-119) and, with -MsiPath, installs the agent by
    hand the safe way. Collects the logs needed to find out why the update failed into a zip on the Desktop.
.DESCRIPTION
    Run as administrator on the PC ("Служба клуба отключена" after «Обновить все ПК», ClubShell 1.0.32 / 1.0.33):

        powershell -NoProfile -ExecutionPolicy Bypass -File recover-agent.ps1
        powershell -NoProfile -ExecutionPolicy Bypass -File recover-agent.ps1 -MsiPath D:\ClubShell-1.0.34.msi

    1. Saves the diagnostics (update / installer logs, update state files, the agent's log of today and yesterday, the
       service configuration, Windows Installer and Service Control Manager events) to
       Desktop\ClubShell-recover-<PC>-<time>.zip.
    2. With -MsiPath: stops the service and waits for it (up to 3 minutes; a stop that hangs is ended), runs
       msiexec /i <msi> /qn /norestart /l*v C:\ProgramData\ClubShell\logs\manual-install-<time>.log
       MSIRESTARTMANAGERCONTROL=Disable, and reports the exit code (0 or 3010 = installed).
    2c. Files a power cut zeroed (D-124, ClubShell 1.0.33 PCs switched off during an update): what the MSI installed
       (appsettings.json, config\*.json, update-public.pem, the executables, the themes) is repaired through Windows
       Installer (from -MsiPath, copied under the package name Windows Installer recorded, else from the cached source),
       appsettings.json if still damaged from the built-in defaults; the Agent's state files in ProgramData are moved
       to <name>.corrupt-<time> and agent.json comes back from agent.json.lastgood.
    3. Always: registers the service again if a rolled-back install left none, sets it to start automatically and starts
       it, then waits until it runs. Before that, unless -NoCleanup or the owner's «Автоочистка» is off, what old versions
       left behind goes (D-122, the Agent's own rules): the update runner's copy and its scheduled task once no update is
       under way, packages of versions up to the installed ones, logs older than 14 days.
    4. Kiosk mode: the kiosk account enabled and not an administrator, the Shell as its Windows shell in its own hive,
       auto-logon on the kiosk (AutoAdminLogon, ForceAutoLogon, no AutoLogonCount, no clear-text password; the password is
       the Agent's, written when it starts — the service is restarted if the account had to be switched, e.g. from the
       technician ClubTech), explorer.exe as the machine-wide shell for administrators, who is on the console now. Prints
       what it fixed and what it found; then reboot the PC.
    Without -MsiPath nothing is installed: the PC keeps the version Windows Installer rolled back to (the console then shows
    it as behind; install the new version by hand once with -MsiPath — from 1.0.34 on the console updates the agent
    itself).
#>
[CmdletBinding()]
param(
    [string] $MsiPath,
    [switch] $NoDiagnostics,
    [switch] $NoCleanup
)

$ErrorActionPreference = 'Continue'
$ServiceName = 'ClubShellAgent'
$data = Join-Path $env:ProgramData 'ClubShell'
$logs = Join-Path $data 'logs'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'

function Say([string] $text, [ConsoleColor] $color = 'Gray') { Write-Host $text -ForegroundColor $color }

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Say 'Запустите от имени администратора (PowerShell → «Запуск от имени администратора»).' Red
    exit 2
}

function Get-State {
    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($svc) { return [string]$svc.Status } else { return 'NotInstalled' }
}

function Wait-State([string[]] $states, [int] $seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        if ($states -contains (Get-State)) { return $true }
        Start-Sleep -Seconds 1
    }
    return ($states -contains (Get-State))
}

# ---- 1. Diagnostics -------------------------------------------------------------------------------------------------
if (-not $NoDiagnostics) {
    $diag = Join-Path $env:TEMP "ClubShell-recover-$stamp"
    New-Item -ItemType Directory -Path $diag -Force | Out-Null
    try {
        if (Test-Path $logs) {
            Get-ChildItem -LiteralPath $logs -File -Filter 'update-*' -ErrorAction SilentlyContinue | Copy-Item -Destination $diag -ErrorAction SilentlyContinue
            Get-ChildItem -LiteralPath $logs -File -Filter 'manual-install-*' -ErrorAction SilentlyContinue | Copy-Item -Destination $diag -ErrorAction SilentlyContinue
            Get-ChildItem -LiteralPath $logs -File -Filter 'agent-*.json' -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTime -Descending | Select-Object -First 2 | Copy-Item -Destination $diag -ErrorAction SilentlyContinue
            Get-ChildItem -LiteralPath $logs -File -Filter 'shell*.log' -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTime -Descending | Select-Object -First 2 | Copy-Item -Destination $diag -ErrorAction SilentlyContinue
        }
        $pending = Join-Path $data 'pending-update'
        if (Test-Path $pending) {
            Get-ChildItem -LiteralPath $pending -File -Filter '*.json' -ErrorAction SilentlyContinue | Copy-Item -Destination $diag -ErrorAction SilentlyContinue
            Get-ChildItem -LiteralPath $pending -Recurse -File -ErrorAction SilentlyContinue |
                Select-Object FullName, Length, LastWriteTime | Format-Table -AutoSize | Out-String -Width 300 |
                Set-Content -LiteralPath (Join-Path $diag 'pending-update-files.txt') -Encoding UTF8
        }
        # The newest Windows Installer logs in %TEMP% of SYSTEM and of this user (MsiLogging=voicewarmupx).
        foreach ($temp in @("$env:windir\Temp", $env:TEMP)) {
            Get-ChildItem -LiteralPath $temp -File -Filter 'MSI*.LOG' -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTime -Descending | Select-Object -First 3 | Copy-Item -Destination $diag -ErrorAction SilentlyContinue
        }
        $info = New-Object System.Collections.Generic.List[string]
        $info.Add("PC $env:COMPUTERNAME, $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')")
        $info.Add("Service: $(Get-State)")
        foreach ($sc in @(@('qc', $ServiceName), @('qfailure', $ServiceName), @('qprivs', $ServiceName), @('queryex', $ServiceName))) {
            $info.Add("--- sc $($sc -join ' ')"); $info.Add(((& sc.exe @sc) | Out-String))
        }
        $info.Add('--- HKLM\SOFTWARE\ClubShell')
        $info.Add(((Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\ClubShell' -ErrorAction SilentlyContinue) | Format-List | Out-String))
        $info.Add('--- Installed ClubShell products')
        foreach ($root in 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall') {
            Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue | ForEach-Object {
                $p = Get-ItemProperty -LiteralPath $_.PSPath -ErrorAction SilentlyContinue
                if ($p.DisplayName -like 'ClubShell*') { $info.Add("$($_.PSChildName)  $($p.DisplayName)  $($p.DisplayVersion)  $($p.InstallDate)") }
            }
        }
        $exe = 'C:\Program Files\ClubShell\Agent\ClubShellAgent.exe'
        if (Test-Path $exe) { $info.Add("ClubShellAgent.exe: $((Get-Item $exe).VersionInfo.ProductVersion), $((Get-Item $exe).LastWriteTime)") }
        $info.Add('--- Scheduled task \ClubShell\AgentUpdate')
        $info.Add(((& schtasks.exe /Query /TN '\ClubShell\AgentUpdate' /V /FO LIST 2>&1) | Out-String))
        Set-Content -LiteralPath (Join-Path $diag 'summary.txt') -Value $info -Encoding UTF8

        $since = (Get-Date).AddDays(-3)
        Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'MsiInstaller'; StartTime = $since } -ErrorAction SilentlyContinue |
            Select-Object TimeCreated, Id, LevelDisplayName, Message | Format-List | Out-String -Width 400 |
            Set-Content -LiteralPath (Join-Path $diag 'events-msiinstaller.txt') -Encoding UTF8
        Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Service Control Manager'; StartTime = $since } -ErrorAction SilentlyContinue |
            Where-Object { $_.Message -match 'ClubShell' } |
            Select-Object TimeCreated, Id, LevelDisplayName, Message | Format-List | Out-String -Width 400 |
            Set-Content -LiteralPath (Join-Path $diag 'events-scm.txt') -Encoding UTF8
        Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'ClubShellAgent'; StartTime = $since } -ErrorAction SilentlyContinue |
            Select-Object -First 200 TimeCreated, Id, LevelDisplayName, Message | Format-List | Out-String -Width 400 |
            Set-Content -LiteralPath (Join-Path $diag 'events-agent.txt') -Encoding UTF8

        $zip = Join-Path ([Environment]::GetFolderPath('Desktop')) "ClubShell-recover-$env:COMPUTERNAME-$stamp.zip"
        Compress-Archive -Path (Join-Path $diag '*') -DestinationPath $zip -Force
        Say "Диагностика сохранена: $zip" Green
    } catch {
        Say "Диагностику собрать не удалось: $($_.Exception.Message)" Yellow
    } finally {
        Remove-Item -LiteralPath $diag -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# ---- 2. Manual install ----------------------------------------------------------------------------------------------
$exitCode = $null
if ($MsiPath) {
    $msi = (Resolve-Path -LiteralPath $MsiPath -ErrorAction SilentlyContinue).Path
    if (-not $msi) {
        Say "Файл $MsiPath не найден." Red
    } else {
        $state = Get-State
        if ($state -ne 'Stopped' -and $state -ne 'NotInstalled') {
            Say 'Останавливаю службу клуба (до 3 минут)…'
            & sc.exe stop $ServiceName | Out-Null
            if (-not (Wait-State @('Stopped', 'NotInstalled') 180)) {
                Say 'Служба не остановилась — завершаю её процесс.' Yellow
                & taskkill.exe /F /FI "SERVICES eq $ServiceName" | Out-Null
                [void](Wait-State @('Stopped', 'NotInstalled') 30)
            }
        }
        New-Item -ItemType Directory -Path $logs -Force | Out-Null
        $log = Join-Path $logs "manual-install-$stamp.log"
        Say "Устанавливаю $msi (журнал $log)…"
        $p = Start-Process -FilePath "$env:windir\System32\msiexec.exe" -Wait -PassThru -ArgumentList @(
            '/i', "`"$msi`"", '/qn', '/norestart', '/l*v', "`"$log`"", 'MSIRESTARTMANAGERCONTROL=Disable')
        $exitCode = $p.ExitCode
        if ($exitCode -eq 0 -or $exitCode -eq 3010 -or $exitCode -eq 1641) {
            Say "Установлено (код $exitCode$(if ($exitCode -ne 0) { ', перезагрузка завершит замену файлов' }))." Green
        } else {
            Say "Установка не удалась: код $exitCode. Пришлите $log и архив диагностики." Red
        }
    }
}

# ---- 2c. Files a power cut zeroed (D-124) ---------------------------------------------------------------------------
# A PC switched off seconds after an update came back with files of the right length and no data (all zero bytes):
# appsettings.json in Program Files (the 1.0.33 Agent then cannot start: SCM 1053 / 7009 / 7000, "'0x00' is an invalid
# start of a value"), the themes, policies.json, crash-history.json, pending-update\shell.json, cache\media\index.json.
# What the MSI installed comes back through a Windows Installer repair (the release MSI with -MsiPath, else the cached
# source); appsettings.json, if still damaged, from the defaults below. The Agent's own state files are moved aside to
# <name>.corrupt-<time> (it starts without them and writes them again); agent.json comes back from agent.json.lastgood.
$damagedStamp = (Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')
$defaultAppSettings = @'
{
  "Serilog": {
    "MinimumLevel": {
      "Default": "Information",
      "Override": {
        "Microsoft": "Warning",
        "System": "Warning"
      }
    }
  },
  "ClubShell": {
    "Dev": false
  }
}
'@
function Test-DamagedFile([string] $path) {
    $ext = [IO.Path]::GetExtension($path).ToLowerInvariant()
    try {
        if ($ext -eq '.exe' -or $ext -eq '.dll') {
            $stream = [IO.File]::Open($path, 'Open', 'Read', 'ReadWrite')
            try { $a = $stream.ReadByte(); $b = $stream.ReadByte() } finally { $stream.Dispose() }
            return -not ($a -eq 0x4D -and $b -eq 0x5A)
        }
        $bytes = [IO.File]::ReadAllBytes($path)
    } catch { return $false }   # locked or unreadable is not evidence of damage
    if ($bytes.Length -eq 0) { return $true }
    if ($ext -eq '.json' -or $ext -eq '.pem' -or $ext -eq '.txt' -or $ext -eq '.etag') {
        if ([Array]::IndexOf($bytes, [byte]0) -ge 0) { return $true }
        $text = [Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xFEFF)
        if ($text.Trim().Length -eq 0) { return $true }
        if ($ext -eq '.json') {
            try { [void]($text | ConvertFrom-Json -ErrorAction Stop); return $false } catch { return $true }
        }
        return $false
    }
    foreach ($x in $bytes) { if ($x -ne 0) { return $false } }   # binary (DPAPI): damaged only when all zero
    return $true
}
function Move-Damaged([string] $path) {
    $target = "$path.corrupt-$damagedStamp"
    try { Move-Item -LiteralPath $path -Destination $target -Force -ErrorAction Stop; return $target } catch { return $null }
}
$installRoot = 'C:\Program Files\ClubShell'
$agentDirReg = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\ClubShell' -Name AgentDir -ErrorAction SilentlyContinue).AgentDir
$agentDir = if ($agentDirReg) { $agentDirReg.TrimEnd('\') } else { Join-Path $installRoot 'Agent' }
function Get-DamagedInstalled {
    $list = New-Object System.Collections.Generic.List[string]
    $candidates = @((Join-Path $agentDir 'appsettings.json'), (Join-Path $agentDir 'update-public.pem'),
        (Join-Path $agentDir 'ClubShellAgent.exe'), (Join-Path $agentDir 'e_sqlite3.dll'),
        (Join-Path (Split-Path -Parent $agentDir) 'Shell\clubshell-shell.exe'))
    $candidates += @(Get-ChildItem -LiteralPath (Join-Path $agentDir 'config') -File -Filter '*.json' -ErrorAction SilentlyContinue | ForEach-Object FullName)
    $candidates += @(Get-ChildItem -LiteralPath (Join-Path $data 'themes') -File -Filter '*.json' -ErrorAction SilentlyContinue | ForEach-Object FullName)
    foreach ($file in $candidates) {
        if ($file -and (Test-Path -LiteralPath $file) -and (Test-DamagedFile $file)) { $list.Add($file) }
    }
    return ,$list
}
$damagedInstalled = Get-DamagedInstalled
if ($damagedInstalled.Count -gt 0) {
    Say "Повреждены (нули) установленные файлы: $($damagedInstalled -join ', ')" Yellow
    $wi = $null; $productCode = $null; $packageName = $null
    try {
        $wi = New-Object -ComObject WindowsInstaller.Installer
        foreach ($code in $wi.Products) {
            $name = $wi.GetType().InvokeMember('ProductInfo', 'GetProperty', $null, $wi, @($code, 'ProductName'))
            if ($name -eq 'ClubShell') {
                $productCode = $code
                $packageName = $wi.GetType().InvokeMember('ProductInfo', 'GetProperty', $null, $wi, @($code, 'PackageName'))
            }
        }
    } catch { }
    $repairLog = Join-Path $logs "repair-$stamp.log"
    New-Item -ItemType Directory -Path $logs -Force | Out-Null
    if ($productCode) {
        $repairArgs = $null
        if ($msi) {
            # The repair source must carry the name Windows Installer recorded (agent-1.0.33.msi for a PC the Agent
            # updated up to 1.0.33): otherwise 1603 "SECREPAIR: Error determining package source type".
            $source = $msi
            if ($packageName -and ([IO.Path]::GetFileName($msi) -ne $packageName)) {
                $repairDir = Join-Path $env:TEMP "ClubShell-repair-$stamp"
                New-Item -ItemType Directory -Path $repairDir -Force | Out-Null
                $source = Join-Path $repairDir $packageName
                Copy-Item -LiteralPath $msi -Destination $source -Force
            }
            $repairArgs = @('/fvamus', "`"$source`"", '/qn', '/norestart', '/l*v', "`"$repairLog`"", 'MSIRESTARTMANAGERCONTROL=Disable')
        } else {
            $repairArgs = @('/famus', $productCode, '/qn', '/norestart', '/l*v', "`"$repairLog`"", 'MSIRESTARTMANAGERCONTROL=Disable')
        }
        Say "Восстанавливаю файлы ClubShell через Windows Installer (журнал $repairLog)…"
        $p = Start-Process -FilePath "$env:windir\System32\msiexec.exe" -Wait -PassThru -ArgumentList $repairArgs
        Say "Восстановление завершилось с кодом $($p.ExitCode)." $(if ($p.ExitCode -eq 0 -or $p.ExitCode -eq 3010) { 'Green' } else { 'Yellow' })
    } else {
        Say 'ClubShell не найден среди установленных продуктов Windows Installer; восстанавливаю что могу сам.' Yellow
    }
    foreach ($file in (Get-DamagedInstalled)) {
        $moved = Move-Damaged $file
        if ([IO.Path]::GetFileName($file) -eq 'appsettings.json') {
            [IO.File]::WriteAllText($file, $defaultAppSettings, (New-Object System.Text.UTF8Encoding($false)))
            Say "  appsettings.json записан из значений по умолчанию (повреждённый: $moved)" Green
        } elseif ($file -like (Join-Path $data 'themes\*')) {
            Say "  тема $([IO.Path]::GetFileName($file)) убрана в $moved (служба 1.0.34+ запишет её заново)" Yellow
        } else {
            Say "  $file по-прежнему повреждён — установите ClubShell заново: recover-agent.ps1 -MsiPath <ClubShell-x.y.z.msi>" Red
        }
    }
}
# The Agent's own state files under C:\ProgramData\ClubShell (not the logs, not the themes handled above).
$stateFiles = @(Get-ChildItem -LiteralPath $data -Recurse -File -Force -ErrorAction SilentlyContinue | Where-Object {
    $_.FullName -notlike (Join-Path $data 'logs\*') -and $_.FullName -notlike (Join-Path $data 'themes\*') -and
    $_.Name -notlike '*.corrupt-*' -and $_.Name -notlike '*.tmp' -and
    ($_.Extension -eq '.json' -or $_.FullName -like (Join-Path $data 'secure\*')) -and
    -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) })
foreach ($file in $stateFiles) {
    if (-not (Test-DamagedFile $file.FullName)) { continue }
    $moved = Move-Damaged $file.FullName
    if (-not $moved) { Say "  $($file.FullName) повреждён, но убрать его не удалось" Red; continue }
    if ($file.Name -eq 'agent.json') {
        $lastGood = "$($file.FullName).lastgood"
        if ((Test-Path -LiteralPath $lastGood) -and -not (Test-DamagedFile $lastGood)) {
            Copy-Item -LiteralPath $lastGood -Destination $file.FullName -Force
            Say "  agent.json был повреждён ($moved) — восстановлен из agent.json.lastgood" Green
        } else {
            Say "  agent.json был повреждён ($moved), копии нет — служба создаст его заново; адрес сервера задайте снова (ClubShellSetup.exe SERVERURL=…)" Red
        }
    } else {
        Say "  $($file.FullName) был повреждён — убран в $moved, служба начнёт без него" Green
    }
}

# ---- 2b. Leftovers of old versions (D-122) ---------------------------------------------------------------------------
# The same rules as the Agent's automatic cleanup (UpdateCleanup), for a PC whose Agent is too old or not running to do it:
# the update runner's copy, its scheduled task and a job no runner will finish (once no update is under way), packages of
# versions up to the installed ones, partial downloads older than two days, logs older than 14 days (never the 5 newest
# nor one written in the last hour). Only inside C:\ProgramData\ClubShell, never through a link. Off with -NoCleanup or
# when the owner turned «Автоочистка» off (storage.cleanup.enabled = false in agent.json or the server config cache).
function Test-Link([IO.FileSystemInfo] $item) { return [bool]($item.Attributes -band [IO.FileAttributes]::ReparsePoint) }
function Remove-Tree([string] $path) {
    $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    if (-not $item) { return 0 }
    $freed = 0
    if ($item.PSIsContainer -and -not (Test-Link $item)) {
        foreach ($child in Get-ChildItem -LiteralPath $path -Force -ErrorAction SilentlyContinue) { $freed += Remove-Tree $child.FullName }
    } elseif (-not $item.PSIsContainer -and -not (Test-Link $item)) { $freed = $item.Length }
    try { $item.Delete(); return $freed } catch { return 0 }   # a link goes as a link: Delete() never follows it
}
function Test-Cleanup-Off {
    foreach ($file in (Join-Path $data 'agent.json'), (Join-Path $data 'cache\server-config.json')) {
        try {
            $json = Get-Content -LiteralPath $file -Raw -ErrorAction Stop | ConvertFrom-Json
            if ($json.storage -and $json.storage.cleanup -and $json.storage.cleanup.enabled -eq $false) { return $true }
        } catch { }
    }
    return $false
}
function Get-SemVer([string] $text) {
    if ($text -match '^\s*(\d+)\.(\d+)\.(\d+)') { return [version]"$($Matches[1]).$($Matches[2]).$($Matches[3])" } else { return $null }
}
if ($NoCleanup) {
    Say 'Очистка остатков старых версий пропущена (-NoCleanup).'
} elseif (Test-Cleanup-Off) {
    Say 'Очистка остатков старых версий выключена владельцем («Автоочистка»).'
} elseif ((Get-Item -LiteralPath $data -Force -ErrorAction SilentlyContinue) -and -not (Test-Link (Get-Item -LiteralPath $data -Force))) {
    $freed = 0; $now = Get-Date
    $pendingDir = Join-Path $data 'pending-update'
    $runnerDir = Join-Path $pendingDir 'runner'
    $job = Get-Item -LiteralPath (Join-Path $pendingDir 'agent-update-job.json') -Force -ErrorAction SilentlyContinue
    $inFlight = $job -and ($now - $job.LastWriteTime).TotalHours -lt 2
    $runners = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
        Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($runnerDir + '\', [StringComparison]::OrdinalIgnoreCase) })
    if (-not $inFlight) {
        foreach ($p in $runners | Where-Object { $_.CreationDate -and ($now - $_.CreationDate).TotalHours -ge 1 }) {
            Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
        }
        Start-Sleep -Seconds 1
        $alive = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
            Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($runnerDir + '\', [StringComparison]::OrdinalIgnoreCase) })
        if ($alive.Count -eq 0) {
            & schtasks.exe /Query /TN '\ClubShell\AgentUpdate' 2>$null | Out-Null
            if ($LASTEXITCODE -eq 0) { & schtasks.exe /Delete /TN '\ClubShell\AgentUpdate' /F 2>$null | Out-Null }
            $freed += Remove-Tree $runnerDir
            if ($job -and -not (Test-Path -LiteralPath (Join-Path $pendingDir 'agent-update-result.json'))) { $freed += Remove-Tree $job.FullName }
        }
    }
    $agentVer = Get-SemVer ((Get-Item 'C:\Program Files\ClubShell\Agent\ClubShellAgent.exe' -ErrorAction SilentlyContinue).VersionInfo.ProductVersion)
    $shellVer = Get-SemVer ((Get-Item 'C:\Program Files\ClubShell\Shell\clubshell-shell.exe' -ErrorAction SilentlyContinue).VersionInfo.ProductVersion)
    $downloads = Join-Path $data 'cache\updates'
    $dl = Get-Item -LiteralPath $downloads -Force -ErrorAction SilentlyContinue
    if ($dl -and -not (Test-Link $dl)) {
        foreach ($f in Get-ChildItem -LiteralPath $downloads -File -Force -ErrorAction SilentlyContinue) {
            if ($f.Name -notmatch '^(agent|shell)-(\d+\.\d+\.\d+)[^.]*(?:\.[^.]+)*?\.(msi|exe|zip|tmp)$') { continue }
            $kind = $Matches[1]; $text = $Matches[2]; $ext = $Matches[3]
            $ver = Get-SemVer $text
            $installed = if ($kind -eq 'agent') { $agentVer } else { $shellVer }
            $old = $installed -and $ver -and $ver -le $installed
            $stalePart = $ext -eq 'tmp' -and ($now - $f.LastWriteTime).TotalDays -ge 2
            if (($old -or $stalePart) -and -not $inFlight) { $freed += Remove-Tree $f.FullName }
        }
    }
    $logsItem = Get-Item -LiteralPath $logs -Force -ErrorAction SilentlyContinue
    if ($logsItem -and -not (Test-Link $logsItem)) {
        $all = @(Get-ChildItem -LiteralPath $logs -File -Force -ErrorAction SilentlyContinue |
            Where-Object { @('.log', '.txt', '.json', '.clef', '.gz', '.zip', '.dmp', '.old', '.bak') -contains $_.Extension.ToLowerInvariant() } |
            Sort-Object LastWriteTime -Descending)
        foreach ($f in $all | Select-Object -Skip 5) {
            if (($now - $f.LastWriteTime).TotalDays -ge 14) { $freed += Remove-Tree $f.FullName }
        }
    }
    Say ("Остатки старых версий удалены: освобождено {0:N0} МБ." -f ($freed / 1MB)) Green
}

# ---- 3. The service, whatever happened ------------------------------------------------------------------------------
if ((Get-State) -eq 'NotInstalled') {
    $exe = 'C:\Program Files\ClubShell\Agent\ClubShellAgent.exe'
    if (Test-Path $exe) {
        Say 'Служба отсутствует — регистрирую её заново.' Yellow
        & $exe --install | Out-Null
        & sc.exe privs $ServiceName 'SeTcbPrivilege/SeAssignPrimaryTokenPrivilege/SeIncreaseQuotaPrivilege/SeShutdownPrivilege/SeDebugPrivilege/SeBackupPrivilege/SeRestorePrivilege/SeTakeOwnershipPrivilege' | Out-Null
    } else {
        Say "Нет $exe — установите ClubShell заново: recover-agent.ps1 -MsiPath <ClubShell-x.y.z.msi>" Red
        exit 1
    }
}
& sc.exe config $ServiceName start= auto | Out-Null
& sc.exe failureflag $ServiceName 1 | Out-Null
if ((Get-State) -ne 'Running') {
    Say 'Запускаю службу клуба…'
    & sc.exe start $ServiceName | Out-Null
}
$serviceOk = Wait-State @('Running') 90
if ($serviceOk) {
    $ver = (Get-Item 'C:\Program Files\ClubShell\Agent\ClubShellAgent.exe' -ErrorAction SilentlyContinue).VersionInfo.ProductVersion
    Say "Служба клуба работает (версия $ver). Шелл подключится сам в течение минуты." Green
} else {
    Say "Служба клуба не запустилась (состояние: $(Get-State)). Перезагрузите ПК; если не поможет — пришлите архив диагностики." Red
}

# ---- 4. Kiosk mode (D-119) ------------------------------------------------------------------------------------------
# While the service was down nothing kept kiosk mode: a kiosk profile reset at the end of the last session comes back from
# Default without the Shell as its shell (a Windows desktop), and auto-logon may point at another account. The Agent puts
# both right at every start (the policy's shell replacement and auto-logon, with the kiosk's password only it holds); this
# checks the result, repairs what it can without the password and says what it did.
$fixed = New-Object System.Collections.Generic.List[string]
$problems = New-Object System.Collections.Generic.List[string]
$winlogon = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
$kioskName = $null
try { $kioskName = [string](Get-Content -LiteralPath (Join-Path $data 'agent.json') -Raw -ErrorAction Stop | ConvertFrom-Json).shell.kioskUser.name } catch { }
if (-not $kioskName) { try { $kioskName = [string](Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\ClubShell' -Name KioskUser -ErrorAction Stop).KioskUser } catch { } }
if (-not $kioskName) { $kioskName = 'player' }
$shellExe = 'C:\Program Files\ClubShell\Shell\clubshell-shell.exe'
if ($serviceOk) { Start-Sleep -Seconds 20 }   # the Agent applies the policy a few seconds after it starts

$kiosk = Get-LocalUser -Name $kioskName -ErrorAction SilentlyContinue
if (-not $kiosk) {
    $problems.Add("учётной записи киоска '$kioskName' нет (служба создаст её при запуске)")
} else {
    if (-not $kiosk.Enabled) { Enable-LocalUser -Name $kioskName; $fixed.Add("учётная запись '$kioskName' включена") }
    $admins = Get-LocalGroupMember -SID 'S-1-5-32-544' -ErrorAction SilentlyContinue | Where-Object { $_.SID.Value -eq $kiosk.SID.Value }
    if ($admins) { $problems.Add("'$kioskName' состоит в «Администраторах» — уберите её оттуда") }

    # The Shell as the kiosk's Windows shell, in its own hive (loaded now if the kiosk is not logged on).
    $sid = $kiosk.SID.Value
    $profilePath = (Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$sid" -ErrorAction SilentlyContinue).ProfileImagePath
    $hive = "Registry::HKEY_USERS\$sid"
    $loaded = $false
    if (-not (Test-Path $hive) -and $profilePath) {
        $dat = Join-Path ([Environment]::ExpandEnvironmentVariables($profilePath)) 'NTUSER.DAT'
        if (Test-Path $dat) {
            & reg.exe load "HKU\ClubShellKioskRecover" $dat | Out-Null
            if ($LASTEXITCODE -eq 0) { $hive = 'Registry::HKEY_USERS\ClubShellKioskRecover'; $loaded = $true }
        }
    }
    if (Test-Path $hive) {
        foreach ($key in 'Software\Microsoft\Windows NT\CurrentVersion\Winlogon', 'Software\Microsoft\Windows\CurrentVersion\Policies\System') {
            $path = "$hive\$key"
            $current = (Get-ItemProperty -LiteralPath $path -Name Shell -ErrorAction SilentlyContinue).Shell
            if ($current -ne $shellExe -and (Test-Path $shellExe)) {
                if (-not (Test-Path $path)) { New-Item -Path $path -Force | Out-Null }
                Set-ItemProperty -LiteralPath $path -Name Shell -Value $shellExe -Type String
                $fixed.Add("оболочка киоска ($key) = clubshell-shell.exe (было: $(if ($current) { $current } else { 'explorer.exe' }))")
            }
        }
    } else {
        $problems.Add("профиля киоска нет: его создаст вход в Windows, служба клуба поставит в него оболочку и закроет рабочий стол")
    }
    if ($loaded) { [GC]::Collect(); Start-Sleep -Milliseconds 500; & reg.exe unload 'HKU\ClubShellKioskRecover' | Out-Null }
}

# Auto-logon of the kiosk (the password is the Agent's: it writes it at start; here only the account and the switches).
$w = Get-ItemProperty -LiteralPath $winlogon -ErrorAction SilentlyContinue
if ($w.DefaultUserName -ne $kioskName) {
    $problems.Add("автовход был на '$($w.DefaultUserName)', а не на киоск '$kioskName'")
    Set-ItemProperty -LiteralPath $winlogon -Name DefaultUserName -Value $kioskName -Type String
    Set-ItemProperty -LiteralPath $winlogon -Name DefaultDomainName -Value $env:COMPUTERNAME -Type String
    $fixed.Add("автовход переведён на '$kioskName' (пароль запишет служба клуба при следующем запуске — она перезапускается ниже)")
    if ($serviceOk) { & sc.exe stop $ServiceName | Out-Null; [void](Wait-State @('Stopped') 180); & sc.exe start $ServiceName | Out-Null; [void](Wait-State @('Running') 90); Start-Sleep -Seconds 20 }
}
if ($w.AutoAdminLogon -ne '1') { Set-ItemProperty -LiteralPath $winlogon -Name AutoAdminLogon -Value '1' -Type String; $fixed.Add('AutoAdminLogon = 1') }
if ($w.ForceAutoLogon -ne '1') { Set-ItemProperty -LiteralPath $winlogon -Name ForceAutoLogon -Value '1' -Type String; $fixed.Add('ForceAutoLogon = 1') }
if ($null -ne $w.AutoLogonCount) { Remove-ItemProperty -LiteralPath $winlogon -Name AutoLogonCount -ErrorAction SilentlyContinue; $fixed.Add('AutoLogonCount удалён') }
if ($w.DefaultPassword) { Remove-ItemProperty -LiteralPath $winlogon -Name DefaultPassword -ErrorAction SilentlyContinue; $fixed.Add('пароль автовхода открытым текстом удалён (служба хранит его в LSA)') }
# Administrators keep explorer.exe: the kiosk's shell is per user, never machine-wide.
if ($w.Shell -and $w.Shell -ne 'explorer.exe') { $problems.Add("общая оболочка Windows (HKLM Winlogon\Shell) = '$($w.Shell)', ожидается explorer.exe") }
$paused = Test-Path (Join-Path $data 'secure\staff-signin-autologon-paused') -ErrorAction SilentlyContinue
if ($paused) { $problems.Add('автовход приостановлен для входа техника (служба вернёт его, когда техник выйдет)') }

# Who is on the console now.
$console = (& query.exe user 2>$null) | Select-Object -Skip 1 | Where-Object { $_ -match 'console' }
if ($console) {
    $consoleUser = ($console.Trim() -replace '^>', '' -split '\s+')[0]
    if ($consoleUser -and $consoleUser -ne $kioskName) { $problems.Add("сейчас в Windows вошёл '$consoleUser', а не киоск — выйдите из него или перезагрузите ПК") }
}

Say ''
Say "--- Режим киоска ('$kioskName')"
if ($fixed.Count -gt 0) { Say 'Исправлено:' Green; $fixed | ForEach-Object { Say "  + $_" Green } } else { Say 'Исправлять ничего не пришлось.' Green }
if ($problems.Count -gt 0) { Say 'Найдено:' Yellow; $problems | ForEach-Object { Say "  ! $_" Yellow } }
Say 'Перезагрузите ПК (shutdown /r /t 0): он должен войти в киоск с экраном ClubShell.' Cyan

if (-not $serviceOk) { exit 1 }
if ($null -ne $exitCode -and -not ($exitCode -eq 0 -or $exitCode -eq 3010 -or $exitCode -eq 1641)) { exit 1 }
exit 0
