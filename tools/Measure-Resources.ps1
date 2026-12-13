<# Samples SonicSwitch's CPU and memory from OUTSIDE the app, so the measurement never wakes it.
   Usage:  .\Measure-Resources.ps1 -Minutes 10        (run once per state you want to test)
   Note: PowerShell's own sampling is the only periodic activity here; the app is not polled. #>
param([int]$Minutes = 10, [int]$IntervalSeconds = 5)
$p = Get-Process SonicSwitch -ErrorAction Stop
$cpuStart = $p.TotalProcessorTime.TotalSeconds
$peakMB = 0
$thr0 = $p.Threads.Count; $hnd0 = $p.HandleCount; $mem0 = $p.WorkingSet64 / 1MB
$end = (Get-Date).AddMinutes($Minutes)
while ((Get-Date) -lt $end) {
    Start-Sleep -Seconds $IntervalSeconds
    $p.Refresh()
    $peakMB = [math]::Max($peakMB, $p.WorkingSet64 / 1MB)
}
$cpuUsed = $p.TotalProcessorTime.TotalSeconds - $cpuStart
$cores = [Environment]::ProcessorCount
"Start: threads $thr0, handles $hnd0, working set {7:N1} MB   End: threads {6}, handles {8}"  -f 0,0,0,0,0,0,$p.Threads.Count,$mem0,$p.HandleCount
"{0} min window | CPU time used: {1:N3} s | avg CPU: {2:P3} of one core, {3:P3} of whole CPU | working set now: {4:N1} MB, peak: {5:N1} MB | threads: {6}" -f `
  $Minutes, $cpuUsed, ($cpuUsed / ($Minutes * 60)), ($cpuUsed / ($Minutes * 60) / $cores), ($p.WorkingSet64 / 1MB), $peakMB, $p.Threads.Count
