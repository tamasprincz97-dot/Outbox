# What a Windows benchmark host is doing to the measurement, and the settings that quiet it. The Windows counterpart of
# benchmarks/Outbox.Gates/host.sh; see benchmarks/Outbox.Micro/windows-host.md.
#   windows-host.ps1 check            prints the power settings, reserved cores, load and the busiest processes; changes nothing
#   windows-host.ps1 tune             as administrator: boost off, minimum processor state 100%, core parking off
#   windows-host.ps1 restore          as administrator: puts back what tune changed
#   windows-host.ps1 record <csv>     samples the CPU counters once a second until Ctrl+C (run it beside the measurement)
#   windows-host.ps1 summary <csv>    how busy the machine was while record ran
# BenchmarkDotNet switches to the High performance plan for every benchmark process, so tune changes that plan, not the
# active one.
param([ValidateSet('check', 'tune', 'restore', 'record', 'summary')] [string] $Command = 'check', [string] $Path)
$ErrorActionPreference = 'Stop'

$highPerformance = '8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c'
# alias, value for a measurement
$settings = [ordered]@{ PERFBOOSTMODE = 0; PROCTHROTTLEMIN = 100; CPMINCORES = 100 }
$backup = Join-Path $env:LOCALAPPDATA 'outbox-windows-host-backup.json'
$counters = '\Processor(_Total)\% Processor Time', '\System\Processor Queue Length', '\Processor(_Total)\% DPC Time',
    '\Processor(_Total)\% Interrupt Time', '\Processor Information(_Total)\% Processor Performance'

# The last two hexadecimal values powercfg prints for a setting are its AC and DC index, in any display language.
function Get-Setting([string] $alias) {
    $values = @(powercfg /qh $highPerformance SUB_PROCESSOR $alias | Select-String '0x[0-9a-fA-F]{8}\s*$' |
        ForEach-Object { [Convert]::ToInt32(($_.ToString().Trim() -split '\s+')[-1], 16) })
    if ($values.Count -lt 2) { return $null }
    [pscustomobject]@{ AC = $values[-2]; DC = $values[-1] }
}

function Set-Setting([string] $alias, [int] $ac, [int] $dc) {
    powercfg /setacvalueindex $highPerformance SUB_PROCESSOR $alias $ac
    powercfg /setdcvalueindex $highPerformance SUB_PROCESSOR $alias $dc
}

function Get-ActiveScheme { [regex]::Match((powercfg /getactivescheme | Out-String), '[0-9a-fA-F-]{36}').Value }

function Assert-Administrator {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw "$Command needs an administrator prompt" }
}

function Show-Check {
    "== CPU"
    Get-CimInstance Win32_Processor | ForEach-Object { "$($_.Name), $($_.NumberOfCores) cores, $($_.NumberOfLogicalProcessors) logical" }
    "== Power (High performance plan, which BenchmarkDotNet switches to)"
    "active plan: $((powercfg /getactivescheme) -replace '^.*\(|\)$')"
    "boost mode, PERFBOOSTMODE (want 0): $((Get-Setting PERFBOOSTMODE).AC)"
    "minimum processor state, PROCTHROTTLEMIN (want 100): $((Get-Setting PROCTHROTTLEMIN).AC)"
    "unparked cores minimum, CPMINCORES (want 100): $((Get-Setting CPMINCORES).AC)"
    "== Reserved logical processors (ReservedCpuSets, undocumented on client Windows; empty means none)"
    $reserved = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\kernel' -Name ReservedCpuSets -ErrorAction SilentlyContinue).ReservedCpuSets
    if ($reserved) { $mask = [BitConverter]::ToUInt64([byte[]]($reserved + (,0 * 8))[0..7], 0); "mask $mask, logical processors: $((0..63 | Where-Object { $mask -band ([uint64]1 -shl $_) }) -join ',')" }
    "== Windows Update pause (empty means not paused)"
    (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -ErrorAction SilentlyContinue).PauseUpdatesExpiryTime
    "== Load over five seconds (want total below 2%, queue 0)"
    (Get-Counter $counters -SampleInterval 1 -MaxSamples 5).CounterSamples | Group-Object Path |
        ForEach-Object { '{0}: {1:N1}' -f ($_.Name -replace '^\\\\[^\\]+', ''), ($_.Group | Measure-Object CookedValue -Average).Average }
    "== Busiest processes over two seconds (% of one logical processor)"
    (Get-Counter '\Process(*)\% Processor Time' -SampleInterval 2 -MaxSamples 1).CounterSamples |
        Where-Object { $_.InstanceName -notin '_total', 'idle' -and $_.CookedValue -gt 0.5 } | Sort-Object CookedValue -Descending |
        Select-Object -First 10 | ForEach-Object { '{0,-30} {1,6:N1}' -f $_.InstanceName, $_.CookedValue }
}

switch ($Command) {
    'check' { Show-Check }
    'tune' {
        Assert-Administrator
        if (-not (Test-Path $backup)) {
            $saved = [ordered]@{ ActiveScheme = Get-ActiveScheme }
            foreach ($alias in $settings.Keys) {
                $saved[$alias] = Get-Setting $alias
                if ($null -eq $saved[$alias]) { throw "could not read $alias from powercfg; nothing changed" }
            }
            $saved | ConvertTo-Json | Set-Content $backup -Encoding utf8
        }
        foreach ($alias in $settings.Keys) { Set-Setting $alias $settings[$alias] $settings[$alias] }
        powercfg /setactive $highPerformance
        Show-Check
    }
    'restore' {
        Assert-Administrator
        if (-not (Test-Path $backup)) { throw "no backup at ${backup}: tune was not run, or restore already ran" }
        $saved = Get-Content $backup -Raw | ConvertFrom-Json
        foreach ($alias in $settings.Keys) { Set-Setting $alias $saved.$alias.AC $saved.$alias.DC }
        powercfg /setactive $saved.ActiveScheme
        Remove-Item $backup
        "restored: $($saved | ConvertTo-Json -Compress)"
    }
    'record' {
        if (-not $Path) { throw 'record needs a csv path' }
        "recording to $Path once a second; Ctrl+C to stop"
        typeperf @counters -si 1 -o $Path -f CSV -y
    }
    'summary' {
        if (-not $Path) { throw 'summary needs a csv path' }
        $rows = Import-Csv $Path
        $columns = $rows[0].PSObject.Properties.Name | Select-Object -Skip 1
        "$($rows.Count) seconds recorded"
        foreach ($column in $columns) {
            $values = @($rows | ForEach-Object { $_.$column } | Where-Object { $_ -match '^[\d.]+$' } | ForEach-Object { [double]$_ } | Sort-Object)
            if ($values.Count -eq 0) { continue }
            $at = { param($q) $values[[Math]::Min($values.Count - 1, [int]($values.Count * $q))] }
            '{0}: median {1:N1}, p99 {2:N1}, max {3:N1}' -f ($column -replace '^\\\\[^\\]+', ''), (& $at 0.5), (& $at 0.99), $values[-1]
        }
    }
}
