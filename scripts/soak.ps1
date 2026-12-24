<#
.SYNOPSIS
Mede o DvrNext por horas ou dias e grava uma linha por minuto em CSV. Só lê: nunca encerra nem altera nada.

.EXAMPLE
.\scripts\soak.ps1 -ProcessId 1234 -Hours 24

.EXAMPLE
.\scripts\soak.ps1 -ProcessId 1234 -Hours 72 -Output C:\medicoes\dvrnext.csv
#>
param(
    [Parameter(Mandatory = $true)][int]$ProcessId,
    [string]$Output = "",
    [double]$Hours = 24,
    [int]$IntervalSeconds = 60
)
$ErrorActionPreference = "Stop"
if ($IntervalSeconds -lt 1) { throw "IntervalSeconds deve ser 1 ou mais." }
$culture = [Globalization.CultureInfo]::InvariantCulture
$target = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
if (-not $target) { throw "Não há processo com o PID $ProcessId." }
if ($target.ProcessName -ne "DvrNext") { throw "O PID $ProcessId é '$($target.ProcessName)', não o DvrNext." }

# Com "Reabrir automaticamente" ligado há dois processos: o supervisor e o app. O que interessa é o app.
$child = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$ProcessId" | Where-Object { $_.Name -eq "DvrNext.exe" })
if ($child.Count -gt 0) {
    $supervisor = $ProcessId
    $ProcessId = [int]$child[0].ProcessId
    $target = Get-Process -Id $ProcessId
    Write-Host "O PID $supervisor é o supervisor; medindo o aplicativo (PID $ProcessId)."
}
if (-not $Output) { $Output = Join-Path (Get-Location) ("soak-{0}-{1:yyyyMMdd-HHmmss}.csv" -f $ProcessId, (Get-Date)) }
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if (Test-Path -LiteralPath $Output) { throw "O arquivo $Output já existe. Escolha outro nome." }

$startTime = $target.StartTime
$cores = [Environment]::ProcessorCount

function Get-Sample {
    $app = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    # O Windows reaproveita PIDs: só vale o mesmo processo do início.
    if (-not $app -or $app.StartTime -ne $startTime) { return $null }
    $ffmpeg = @{}
    foreach ($item in @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$ProcessId" | Where-Object { $_.Name -eq "ffmpeg.exe" })) {
        $ffmpeg[[int]$item.ProcessId] = ([double]$item.KernelModeTime + [double]$item.UserModeTime) / 1e7
    }
    [pscustomobject]@{
        At = Get-Date; PrivateMB = $app.PrivateMemorySize64 / 1MB; Handles = $app.HandleCount; Threads = $app.Threads.Count
        Cpu = $app.TotalProcessorTime.TotalSeconds; Ffmpeg = $ffmpeg
    }
}
function Format-Number([double]$value) { $value.ToString("0.0", $culture) }

"hora;minutos;memoria_privada_mb;handles;threads;cpu_app_pct;cpu_ffmpeg_pct;processos_ffmpeg" | Set-Content -LiteralPath $Output -Encoding UTF8
Write-Host "Medindo o PID $ProcessId a cada $IntervalSeconds s por $Hours h. Ctrl+C encerra só a medição."
Write-Host "CSV: $Output"

$begin = Get-Date
$until = $begin.AddHours($Hours)
$previous = Get-Sample
$rows = New-Object System.Collections.ArrayList
$ended = $false
try {
    while ((Get-Date) -lt $until) {
        Start-Sleep -Seconds $IntervalSeconds
        $now = Get-Sample
        if (-not $now) { $ended = $true; break }
        $seconds = ($now.At - $previous.At).TotalSeconds
        $ffmpegCpu = 0.0
        foreach ($id in $now.Ffmpeg.Keys) {
            $before = 0.0
            if ($previous.Ffmpeg.ContainsKey($id)) { $before = $previous.Ffmpeg[$id] }
            $ffmpegCpu += [Math]::Max(0.0, $now.Ffmpeg[$id] - $before)
        }
        $row = [pscustomobject]@{
            Minutes = ($now.At - $begin).TotalMinutes; PrivateMB = $now.PrivateMB; Handles = $now.Handles; Threads = $now.Threads
            AppCpu = 100 * ($now.Cpu - $previous.Cpu) / $seconds / $cores; FfmpegCpu = 100 * $ffmpegCpu / $seconds / $cores; Ffmpeg = $now.Ffmpeg.Count
        }
        [void]$rows.Add($row)
        $line = @($now.At.ToString("yyyy-MM-dd HH:mm:ss", $culture), (Format-Number $row.Minutes), (Format-Number $row.PrivateMB), $row.Handles, $row.Threads,
            $row.AppCpu.ToString("0.00", $culture), $row.FfmpegCpu.ToString("0.00", $culture), $row.Ffmpeg) -join ";"
        Add-Content -LiteralPath $Output -Value $line -Encoding UTF8
        $previous = $now
    }
}
finally {
    if ($ended) { Write-Host "O DvrNext (PID $ProcessId) encerrou durante a medição." }
    if ($rows.Count -eq 0) { Write-Host "Nenhuma medida foi concluída." }
    else {
        # A primeira hora é aquecimento; em medições menores, a comparação usa a primeira linha.
        $first = $rows | Where-Object { $_.Minutes -ge 60 } | Select-Object -First 1
        $label = "após a primeira hora"
        if (-not $first) { $first = $rows[0]; $label = "desde a primeira medida (menos de 1 h)" }
        $last = $rows[$rows.Count - 1]
        Write-Host ""
        Write-Host ("Variação {0}, em {1:0.0} min de medição:" -f $label, $last.Minutes)
        foreach ($item in @(@("PrivateMB", "Memória privada (MB)"), @("Handles", "Handles"), @("Threads", "Threads"), @("AppCpu", "CPU do app (%)"), @("FfmpegCpu", "CPU do FFmpeg (%)"), @("Ffmpeg", "Processos FFmpeg"))) {
            $a = [double]$first.($item[0]); $b = [double]$last.($item[0])
            $change = if ($a -ne 0) { "{0:+0.0;-0.0;0.0}%" -f (100 * ($b - $a) / $a) } else { "-" }
            Write-Host ("  {0,-22} início {1,9:0.0}   fim {2,9:0.0}   {3}" -f $item[1], $a, $b, $change)
        }
    }
}