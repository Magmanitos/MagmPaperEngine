param(
  [string]$Application = "$PSScriptRoot/../artifacts/native/MagmPaper.exe",
  [switch]$CheckColorSession
)
$ErrorActionPreference = 'Stop'

function Wait-ColorSession([scriptblock]$condition, [string]$failure) {
  $limit = [System.Diagnostics.Stopwatch]::StartNew()
  while (-not (& $condition)) {
    if ($limit.Elapsed.TotalSeconds -ge 18) { throw $failure }
    Start-Sleep -Milliseconds 80
  }
}

function Test-ColorSession([string]$exe) {
  $data = Join-Path $env:APPDATA 'MagmPaper'
  if (Test-Path -LiteralPath $data) { throw 'Color session test requires a clean MagmPaper profile' }
  $registry = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize'
  $name = 'ColorPrevalence'
  $original = (Get-Item -LiteralPath $registry).GetValue($name)
  $originalMode = (Get-Item -LiteralPath $registry).GetValue('SystemUsesLightTheme')
  $enabled = $original -ne 1
  $expected = [int]$enabled
  $journal = Join-Path $data 'windows-colors-session.json'
  $ownerPath = Join-Path $data 'windows-appearance-owner'
  $taskbarRegistry = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced'
  $taskbarName = 'TaskbarAl'
  $originalAlignment = (Get-Item -LiteralPath $taskbarRegistry).GetValue($taskbarName)
  $alignment = [int]($originalAlignment -eq 0)
  $taskbarJournal = Join-Path $data 'taskbar-behavior-session.json'
  $owner = $null
  New-Item -ItemType Directory -Path $data | Out-Null
  try {
    @{windowsThemeOptions = @{SystemLight = $false; ShellAccent = $enabled}} | ConvertTo-Json |
      Set-Content -LiteralPath (Join-Path $data 'ui.json') -Encoding utf8NoBOM
    @{alignment = $alignment} | ConvertTo-Json |
      Set-Content -LiteralPath (Join-Path $data 'taskbar-behavior.json') -Encoding utf8NoBOM
    foreach ($forced in @($false, $true)) {
      $owner = Start-Process -FilePath $exe -ArgumentList '--autostart' -PassThru
      Wait-ColorSession {
        (Test-Path -LiteralPath $journal) -and ((Get-Item -LiteralPath $registry).GetValue($name) -eq $expected) -and
          ((Get-Item -LiteralPath $registry).GetValue('SystemUsesLightTheme') -eq 0)
      } 'Windows color did not apply during background startup'
      Wait-ColorSession {
        (Test-Path -LiteralPath $taskbarJournal) -and ((Get-Item -LiteralPath $taskbarRegistry).GetValue($taskbarName) -eq $alignment)
      } 'Taskbar alignment did not apply during background startup'
      if ($forced) { $owner.Kill() }
      else {
        $quit = Start-Process -FilePath $exe -ArgumentList '--quit' -PassThru
        if (-not $quit.WaitForExit(30000) -or $quit.ExitCode -ne 0) { throw 'Tray exit did not complete' }
      }
      if (-not $owner.WaitForExit(30000)) { throw 'App did not exit during the color test' }
      Wait-ColorSession {
        -not (Test-Path -LiteralPath $ownerPath) -and -not (Test-Path -LiteralPath $journal) -and
          ((Get-Item -LiteralPath $registry).GetValue($name) -eq $original) -and
          ((Get-Item -LiteralPath $registry).GetValue('SystemUsesLightTheme') -eq $originalMode)
      } "Windows color was not restored after exit (forced: $forced)"
      Wait-ColorSession {
        -not (Test-Path -LiteralPath $taskbarJournal) -and
          ((Get-Item -LiteralPath $taskbarRegistry).GetValue($taskbarName) -eq $originalAlignment)
      } "Taskbar alignment was not restored after exit (forced: $forced)"
    }
    Write-Output '::notice::System colors and taskbar alignment were restored after both tray exit and forced process termination.'
  } finally {
    if ($null -ne $owner -and -not $owner.HasExited) { $owner.Kill(); $owner.WaitForExit() }
    if ($null -eq $original) { Remove-ItemProperty -LiteralPath $registry -Name $name -ErrorAction SilentlyContinue }
    else { Set-ItemProperty -LiteralPath $registry -Name $name -Value $original }
    if ($null -eq $originalMode) { Remove-ItemProperty -LiteralPath $registry -Name 'SystemUsesLightTheme' -ErrorAction SilentlyContinue }
    else { Set-ItemProperty -LiteralPath $registry -Name 'SystemUsesLightTheme' -Value $originalMode }
    if ($null -eq $originalAlignment) { Remove-ItemProperty -LiteralPath $taskbarRegistry -Name $taskbarName -ErrorAction SilentlyContinue }
    else { Set-ItemProperty -LiteralPath $taskbarRegistry -Name $taskbarName -Value $originalAlignment }
    Remove-Item -LiteralPath $data -Recurse -Force
  }
}

try {
$report = Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts/smoke'
New-Item -ItemType Directory -Path $report -Force | Out-Null
Remove-Item (Join-Path $report 'failure.txt'), (Join-Path $report 'report.json'), (Join-Path $report 'trace.txt') -ErrorAction SilentlyContinue
$dumpKey = 'HKLM:\Software\Microsoft\Windows\Windows Error Reporting\LocalDumps\MagmPaper.exe'
if ($env:GITHUB_ACTIONS -eq 'true') {
  New-Item $dumpKey -Force | Out-Null
  New-ItemProperty $dumpKey -Name DumpFolder -Value $report -PropertyType ExpandString -Force | Out-Null
  New-ItemProperty $dumpKey -Name DumpType -Value 2 -PropertyType DWord -Force | Out-Null
}
$process = Start-Process -FilePath $Application -ArgumentList '--smoke-test', ('"{0}"' -f $report) -PassThru
if (-not $process.WaitForExit(180000)) { $process.Kill(); throw 'Native WPF/GPU test timed out' }
$failure = Join-Path $report 'failure.txt'
if (Test-Path $failure) {
  $message = (Get-Content $failure -Raw).Replace('%','%25').Replace("`r",'%0D').Replace("`n",'%0A')
  if (Test-Path (Join-Path $report 'trace.txt')) { $message += '%0A' + (Get-Content (Join-Path $report 'trace.txt') -Raw).Replace("`r",'%0D').Replace("`n",'%0A') }
  $events = Get-WinEvent -FilterHashtable @{ LogName='Application'; StartTime=(Get-Date).AddMinutes(-4); Level=2 } -ErrorAction SilentlyContinue | Where-Object { $_.Message -match 'MagmPaper|av_libglesv2' }
  if ($events) { $message += '%0A' + ($events.Message -join "`n").Replace("`r",'%0D').Replace("`n",'%0A') }
  Write-Output "::error::$message"
  throw 'Native UI/GPU validation failed'
}
if ($process.ExitCode -ne 0) { throw "Native application exited with $($process.ExitCode)" }
$result = Get-Content (Join-Path $report 'report.json') -Raw | ConvertFrom-Json
if (-not $result.passed) { throw 'Native app did not confirm validation' }
Get-Content (Join-Path $report 'report.json') -Raw | Write-Output
Write-Output ('::notice::Native WPF/GLSL passed. Working set: {0:N1} MiB; idle CPU: {1:N1} ms over {2:N0} ms; {3} checks.' -f ($result.workingSetBytes/1MB), $result.idleCpuMilliseconds, $result.idleSampleMilliseconds, $result.tests.Count)
if ($CheckColorSession -and $env:GITHUB_ACTIONS -eq 'true') { Test-ColorSession $Application }

} catch {
  $message = ($_ | Out-String).Replace('%','%25').Replace("`r",'%0D').Replace("`n",'%0A')
  if (Test-Path (Join-Path $report 'trace.txt')) { $message += '%0A' + (Get-Content (Join-Path $report 'trace.txt') -Raw).Replace("`r",'%0D').Replace("`n",'%0A') }
  $events = Get-WinEvent -FilterHashtable @{ LogName='Application'; StartTime=(Get-Date).AddMinutes(-4); Level=2 } -ErrorAction SilentlyContinue | Where-Object { $_.Message -match 'MagmPaper|av_libglesv2' }
  if ($events) { $message += '%0A' + ($events.Message -join "`n").Replace("`r",'%0D').Replace("`n",'%0A') }
  Write-Output "::error::$message"
  throw
}
finally { if ($env:GITHUB_ACTIONS -eq 'true') { Remove-Item $dumpKey -ErrorAction SilentlyContinue } }
