# All suites use a private loopback host. The HTTP suite does not start Chrome.
param([string]$Screenshots, [string]$Chrome = "$env:ProgramFiles\Google\Chrome\Application\chrome.exe",
    [ValidateSet('Release','Debug')][string]$Configuration = 'Release',
    [ValidateSet('All','Review','Http')][string]$Suite = 'All')
$ErrorActionPreference = 'Stop'
$fixture = [IO.Directory]::CreateTempSubdirectory('formlight-browser-')
$clients = [Collections.Generic.List[object]]::new()
$script:requestId = 0
. "$PSScriptRoot/browser/driver.ps1"

try {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    $listener.Stop()
    $url = "http://127.0.0.1:$port/"
    $dll = (Resolve-Path "$PSScriptRoot/../tests/Formlight.Agent.Checks/bin/$Configuration/net11.0/Formlight.Agent.Checks.dll").Path
    $web = Start-TestProcess dotnet @($dll,'--browser-fixture',"$port") -CaptureOutput
    $errors = $web.StandardError.ReadToEndAsync()
    do {
        $line = $web.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(15)).GetAwaiter().GetResult()
        if ($null -eq $line) { throw 'Host exited' }
    } until ($line -match '^Access code: ([A-F0-9]{32})$')
    $code = $Matches[1]
    $logs = $web.StandardOutput.ReadToEndAsync()
    & "$PSScriptRoot/browser/http.ps1" $url $port
    if ($Suite -eq 'Http') { return }

    $profile = Join-Path $fixture.FullName 'chrome'
    $browser = Start-TestProcess $Chrome @('--headless=new','--disable-background-networking','--disable-extensions',
        '--no-default-browser-check','--no-first-run','--remote-debugging-port=0',"--user-data-dir=$profile",
        '--window-size=1440,960','--disable-dev-shm-usage','about:blank')
    $chromeErrors = $browser.StandardError.ReadToEndAsync()
    $portFile = Join-Path $profile DevToolsActivePort
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 100
        if ($browser.HasExited -or $timer.Elapsed.TotalSeconds -gt 12) { throw 'Chrome startup failed' }
    } until ((Test-Path -LiteralPath $portFile) -and ([IO.File]::ReadAllText($portFile) -match '\A(\d+)\r?\n'))
    $debug = "http://127.0.0.1:$($Matches[1])"
    $cli = "$PSScriptRoot/../src/Formlight.Agent.Cli/bin/$Configuration/net11.0/Formlight.Agent.Cli.dll"

    # Scenarios run in order, sharing the signed-in tabs and the same temporary project roots.
    $scenarios = if ($Suite -eq 'Review') {
        'login','review'
    } else {
        'login','conversation','workspaces','models','context','attachments','finish','review','web','organize','plan','interaction','workbench','personalization'
    }
    foreach ($scenario in $scenarios) {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        Write-Host "Checking $scenario"
        . "$PSScriptRoot/browser/$scenario.ps1"
        Write-Host "Completed $scenario ($($clock.ElapsedMilliseconds) ms)"
    }
}
catch {
    $testFailure = $_
    throw
}
finally {
    $failures = @()
    try { Stop-TestProcess $browser 'Chrome' } catch { $failures += "Chrome: $_" }
    foreach ($client in $clients) { $client.Dispose() }
    try { Stop-TestProcess $web 'Web fixture' } catch { $failures += "Web fixture: $_" }
    if (($testFailure -or $failures.Count) -and $chromeErrors -and $chromeErrors.IsCompletedSuccessfully) {
        $tail = $chromeErrors.Result
        if ($tail) { Write-Warning $tail.Substring([Math]::Max(0, $tail.Length - 2000)) }
    }
    if ($errors -and $errors.IsCompletedSuccessfully) { $errors.Result | Write-Host }
    if ($logs -and $logs.IsCompletedSuccessfully) { $logs.Result | Write-Host }
    if ($failures.Count) {
        if (!$testFailure) { throw ($failures -join [Environment]::NewLine) }
        Write-Warning ($failures -join [Environment]::NewLine)
    } elseif ($fixture.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        $fixture.Name.StartsWith('formlight-browser-')) {
        $objects = Join-Path $fixture.FullName 'review-example/.git/objects'
        if ($IsWindows -and (Test-Path -LiteralPath $objects)) {
            Get-ChildItem -LiteralPath $objects -File -Force -Recurse | ForEach-Object { $_.IsReadOnly = $false }
        }
        $fixture.Delete($true)
    }
}
