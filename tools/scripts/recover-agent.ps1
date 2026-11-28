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
    3. Always: registers the service again if a rolled-back install left none, sets it to start automatically and starts
       it, then waits until it runs.
    Without -MsiPath nothing is installed: the PC keeps the version Windows Installer rolled back to (the console then shows
    it as behind; install the new version by hand once with -MsiPath — from 1.0.34 on the console updates the agent
    itself).
#>
[CmdletBinding()]
param(
    [string] $MsiPath,
    [switch] $NoDiagnostics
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
if (Wait-State @('Running') 90) {
    $ver = (Get-Item 'C:\Program Files\ClubShell\Agent\ClubShellAgent.exe' -ErrorAction SilentlyContinue).VersionInfo.ProductVersion
    Say "Служба клуба работает (версия $ver). Шелл подключится сам в течение минуты." Green
    if ($null -ne $exitCode -and -not ($exitCode -eq 0 -or $exitCode -eq 3010 -or $exitCode -eq 1641)) { exit 1 }
    exit 0
}
Say "Служба клуба не запустилась (состояние: $(Get-State)). Перезагрузите ПК; если не поможет — пришлите архив диагностики." Red
exit 1
