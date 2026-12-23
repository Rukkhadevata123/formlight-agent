function Start-TestProcess([string]$File, [string[]]$Arguments, [switch]$CaptureOutput) {
    $start = [Diagnostics.ProcessStartInfo]::new($File)
    $start.WorkingDirectory = $fixture.FullName
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $CaptureOutput.IsPresent
    $start.RedirectStandardError = $true
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
    return [Diagnostics.Process]::Start($start)
}

function Stop-TestProcess($Process, [string]$Name) {
    if (!$Process) { return }
    try {
        if (!$Process.HasExited) {
            try {
                if ($Name -eq 'Chrome') {
                    if ($a) { $null = Invoke-BrowserCommand $a Browser.close }
                } else {
                    [IO.File]::WriteAllText((Join-Path $fixture.FullName 'stop-host'), '')
                }
            } catch {
                # Chrome may close the DevTools socket before acknowledging Browser.close.
                if (!$Process.HasExited) { Write-Verbose "$Name shutdown signal: $_" }
            }
        }
        if (!$Process.WaitForExit(8000)) {
            Write-Warning "$Name did not exit after shutdown. Stopping the test process tree."
            try { $Process.Kill($true) }
            catch { if (!$Process.WaitForExit(2000)) { throw } }
            if (!$Process.WaitForExit(5000)) { throw "$Name is still running." }
            throw "$Name needed forced shutdown."
        } elseif ($Process.ExitCode -ne 0) {
            throw "$Name exited with code $($Process.ExitCode)."
        }
        "Stopped $Name (PID $($Process.Id))"
    } finally { $Process.Dispose() }
}

function Invoke-BrowserCommand($Tab, $Method, $Params = @{}) {
    $token = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(12))
    try {
        $id = ++$script:requestId
        $request = @{id = $id; method = $Method; params = $Params} | ConvertTo-Json -Depth 6 -Compress
        $bytes = [Text.Encoding]::UTF8.GetBytes($request)
        $null = $Tab.SendAsync([ArraySegment[byte]]::new($bytes), 'Text', $true, $token.Token).GetAwaiter().GetResult()
        $buffer = [byte[]]::new(65536)
        do {
            $data = [IO.MemoryStream]::new()
            do {
                $chunk = $Tab.ReceiveAsync([ArraySegment[byte]]::new($buffer), $token.Token).GetAwaiter().GetResult()
                if ($chunk.MessageType -eq 'Close') { throw 'Tab closed unexpectedly' }
                $data.Write($buffer, 0, $chunk.Count)
            } until ($chunk.EndOfMessage)
            $reply = [Text.Encoding]::UTF8.GetString($data.ToArray()) | ConvertFrom-Json
            $data.Dispose()
        } until ($reply.id -eq $id)
        if ($reply.error -or $reply.result.exceptionDetails) { throw "Chrome failed $Method $($reply.result.exceptionDetails.exception.description)" }
        return $reply.result
    } catch [OperationCanceledException] {
        throw "Chrome did not answer $Method in 12s."
    } finally { $token.Dispose() }
}

function Open-TestTab($Url) {
    $entry = Invoke-RestMethod -Method Put -Uri "$debug/json/new?about:blank" -TimeoutSec 5
    $tab = [Net.WebSockets.ClientWebSocket]::new()
    $clients.Add($tab)
    $null = $tab.ConnectAsync([uri]$entry.webSocketDebuggerUrl, [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $null = Invoke-BrowserCommand $tab Page.navigate @{url=$Url}
    return $tab
}

function Invoke-Page($Tab, [string]$Js) {
    $response = Invoke-BrowserCommand $Tab Runtime.evaluate @{expression=$Js; returnByValue=$true; userGesture=$true}
    return $response.result.value
}

function Wait-PageState($Tab, [string]$Js) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if (Invoke-Page $Tab $Js) { return }
        Start-Sleep -Milliseconds 100
    } until ($timer.Elapsed.TotalSeconds -gt 14)
    throw "Page timed out waiting for $Js. $(Invoke-Page $Tab 'document.body?.innerText.slice(-500)')"
}

function Save-View($Tab, $Name) {
    if (!$Screenshots) { return }
    $null = [IO.Directory]::CreateDirectory($Screenshots)
    # Wait for finite transitions, not the running indicator.
    $null = Invoke-BrowserCommand $Tab Page.bringToFront
    Wait-PageState $Tab "!document.getAnimations().some(a=>a.playState==='running' && a.effect.getTiming().iterations!==Infinity)"
    # Hide the local account and temporary directory in documentation captures only.
    $path = ConvertTo-Json $fixture.FullName -Compress
    $null = Invoke-Page $Tab @"
(() => {
    const nodes = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    const changed = [];
    while (nodes.nextNode()) {
        const node = nodes.currentNode;
        if (!node.data.includes($path)) continue;
        changed.push([node, node.data]);
        node.data = node.data.replaceAll($path, 'C:\\Projects');
    }
    window.restorePaths = () => { for (const [node, original] of changed) node.data = original; };
})()
"@
    try { $png = Invoke-BrowserCommand $Tab Page.captureScreenshot @{format='png'} }
    finally { $null = Invoke-Page $Tab 'window.restorePaths(); delete window.restorePaths' }
    [IO.File]::WriteAllBytes((Join-Path $Screenshots "$Name.png"), [Convert]::FromBase64String($png.data))
}

function Test-MessageAlignment($Tab) {
    $edges = Invoke-Page $Tab @'
(() => {
    const code = document.querySelector('.prose pre').getBoundingClientRect();
    const composer = document.querySelector('.composer').getBoundingClientRect();
    return [innerWidth, code.left - composer.left, code.right - composer.right];
})()
'@
    if ([Math]::Abs($edges[1]) -gt 0.5 -or [Math]::Abs($edges[2]) -gt 0.5) {
        throw "Code and composer at $($edges[0])px differ by $($edges[1])px on the left and $($edges[2])px on the right."
    }
}

function Set-PageFields($Tab, [Collections.IDictionary]$Values, [ValidateSet('input','change')]$Event = 'change') {
    $json = ConvertTo-Json $Values -Compress
    $null = Invoke-Page $Tab @"
for (const [name, value] of Object.entries($json)) {
    const input = document.querySelector('[name="' + name + '"]');
    input.value = value;
    input.dispatchEvent(new Event('$Event', {bubbles: true}));
}
"@
}

function Send-Prompt($Tab, $Prompt = '请检查这个项目的程序入口') {
    $value = ConvertTo-Json $Prompt -Compress
    $null = Invoke-Page $Tab "var input=document.querySelector('textarea'); input.value=$value;input.dispatchEvent(new Event('input',{bubbles:true}));true"
    Wait-PageState $Tab "!!document.querySelector('.send:enabled')"
    $null = Invoke-Page $Tab "document.querySelector('.send').click()"
}

function Select-Workspace($Tab, $Path, [switch] $Recent, [switch] $Capture) {
    $rootJson = ConvertTo-Json $Path -Compress
    $null = Invoke-Page $Tab "document.querySelector('.workspace-picker').click()"
    Wait-PageState $Tab "!!document.querySelector('#workspace-path')"
    if ($Recent) {
        $null = Invoke-Page $Tab "Array.from(document.querySelectorAll('.choose-recent')).find(b=>b.querySelector('span small').textContent===$rootJson).click()"
    } else {
        $null = Invoke-Page $Tab "var p=document.querySelector('#workspace-path');p.value=$rootJson;p.dispatchEvent(new Event('input',{bubbles:true}));true"
        Wait-PageState $Tab "!!document.querySelector('.check-path:enabled')"
        $null = Invoke-Page $Tab "document.querySelector('.check-path').click()"
    }
    Wait-PageState $Tab "document.querySelector('.target-card strong')?.textContent===$rootJson"
    if ($Capture) { Save-View $Tab 'workspaces' }
    $null = Invoke-Page $Tab "document.querySelector('.use-workspace').click()"
    Wait-PageState $Tab "!document.querySelector('.workspaces') && !!document.querySelector('.welcome textarea') && document.querySelector('.workspace-picker').title===$rootJson"
}
