# Requires Chrome. Use a private browser profile and a simulated Responses transport.
param([string]$Screenshots, [string]$Chrome = "$env:ProgramFiles\Google\Chrome\Application\chrome.exe",
    [ValidateSet('Release','Debug')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$fixture = [IO.Directory]::CreateTempSubdirectory('formlight-browser-')
$clients = [Collections.Generic.List[object]]::new()
$script:requestId = 0

function Start-TestProcess([string]$File, [string[]]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($File)
    $start.WorkingDirectory = $fixture.FullName
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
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

function Send-Prompt($Tab, $Prompt = '请检查这个项目的程序入口') {
    $null = Invoke-Page $Tab "var input=document.querySelector('textarea'); input.value='$Prompt';input.dispatchEvent(new Event('input',{bubbles:true}));true"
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

try {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    $listener.Stop()
    $url = "http://127.0.0.1:$port/"
    $dll = (Resolve-Path "$PSScriptRoot/../tests/Formlight.Agent.Checks/bin/$Configuration/net11.0/Formlight.Agent.Checks.dll").Path
    $web = Start-TestProcess dotnet @($dll,'--browser-fixture',"$port")
    $errors = $web.StandardError.ReadToEndAsync()
    do {
        $line = $web.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(15)).GetAwaiter().GetResult()
        if ($null -eq $line) { throw 'Host exited' }
    } until ($line -match '^Access code: ([A-F0-9]{32})$')
    $code = $Matches[1]
    $logs = $web.StandardOutput.ReadToEndAsync()
    $rejected = Invoke-WebRequest $url -Headers @{Origin='https://foreign.invalid'} -SkipHttpErrorCheck
    if ($rejected.StatusCode -ne 403) { throw 'Foreign origin accepted' }
    # A browser can retain cookies after a restart on the same port, or use several hosts at once.
    $session = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
    $csrf = "Formlight.Agent.Csrf.$port"
    $other = "Formlight.Agent.Csrf.$($port - 1).other"
    foreach ($name in $csrf, "$csrf.retired", $other) {
        $session.Cookies.Add([uri]$url, [Net.Cookie]::new($name, 'stale', '/'))
    }
    $null = Invoke-WebRequest "${url}login" -WebSession $session
    $cookies = $session.Cookies.GetCookies($url)
    $current = @($cookies | Where-Object { $_.Name.StartsWith("$csrf.") })
    if ($current.Count -ne 1 -or $current[0].Value -eq 'stale' -or $cookies[$csrf] -or !$cookies[$other]) {
        throw 'Retired CSRF cookies were reused or another port was affected.'
    }
    $invalid = Invoke-WebRequest "${url}login" -WebSession $session -Method Post -Body @{accessCode='invalid'} -SkipHttpErrorCheck
    if ($invalid.StatusCode -ne 400) { throw 'Missing antiforgery token was accepted.' }
    'PASS fresh antiforgery cookie, port-scoped cleanup and rejection of missing token'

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
    $a = Open-TestTab $url
    Wait-PageState $a "!!document.querySelector('[name=accessCode]')"
    $null = Invoke-BrowserCommand $a Page.bringToFront
    Wait-PageState $a "document.readyState==='complete' && document.activeElement.matches('.gate h1')"
    Save-View $a 'login'
    if (!(Invoke-Page $a "getComputedStyle(document.activeElement).outlineStyle==='none'")) { throw 'Login heading shows a focus ring' }
    foreach ($target in '[name=accessCode]', '.gate button') {
        $null = Invoke-BrowserCommand $a Input.dispatchKeyEvent @{type='keyDown';key='Tab';code='Tab';windowsVirtualKeyCode=9}
        $null = Invoke-BrowserCommand $a Input.dispatchKeyEvent @{type='keyUp';key='Tab';code='Tab';windowsVirtualKeyCode=9}
        Wait-PageState $a "document.activeElement.matches('$target') && getComputedStyle(document.activeElement).outlineStyle!=='none'"
    }
    'PASS login heading has no ring and keyboard focus stays visible on form controls'
    $null = Invoke-Page $a "document.querySelector('[name=accessCode]').value='$code';document.querySelector('form').requestSubmit()"
    Wait-PageState $a "!!document.querySelector('.manage')"
    Wait-PageState $a "!!document.querySelector('.choose-first') && !document.querySelector('textarea')"
    # The exit assertions require motion even on Windows runners that disable animations.
    # Tab B separately exercises the reduced-motion layout.
    $null = Invoke-BrowserCommand $a Emulation.setEmulatedMedia @{features=@(@{name='prefers-reduced-motion'; value='no-preference'})}
    Wait-PageState $a "matchMedia('(prefers-reduced-motion: no-preference)').matches"
    Save-View $a 'empty'
    $null = Invoke-Page $a "document.querySelector('.workspace-picker').click()"
    Wait-PageState $a "!!document.querySelector('.workspaces')"
    # A slow exit must still finish before Blazor removes the panel.
    $null = Invoke-BrowserCommand $a Animation.enable
    $null = Invoke-BrowserCommand $a Animation.setPlaybackRate @{playbackRate=0.4}
    $null = Invoke-Page $a "window.workspacesClosed=false;document.querySelector('.workspaces').addEventListener('animationend',e=>{if(e.animationName==='panel-out')window.workspacesClosed=true});document.querySelector('.shade').click()"
    Wait-PageState $a "window.workspacesClosed && !document.querySelector('.workspaces')"
    $null = Invoke-BrowserCommand $a Animation.setPlaybackRate @{playbackRate=1}
    $null = Invoke-BrowserCommand $a Animation.disable
    $root = Join-Path $fixture.FullName 'demo-project'
    $second = Join-Path $fixture.FullName 'other/demo-project'
    Select-Workspace $a $root
    'PASS authenticated web startup without pre-registered workspaces'
    $null = Invoke-Page $a "document.querySelector('.manage').click()"
    Wait-PageState $a "document.querySelector('#key')?.type==='password'"
    $null = Invoke-Page $a @'
for (const [id,value] of Object.entries({'provider-id':'example',endpoint:'https://provider.invalid/api',model:'demo-model',key:'browser-fixture'})) {
   const input=document.getElementById(id);input.value=value;input.dispatchEvent(new Event('change',{bubbles:true}));
}
document.querySelector('.panel input[type=checkbox]')?.click();
document.querySelector('.panel form').requestSubmit()
'@
    Wait-PageState $a "!document.querySelector('.panel') && document.querySelector('.model-picker.picker')?.dataset.choice.includes('example')"
    $config = Join-Path $fixture.FullName settings.json
    $cli = "$PSScriptRoot/../src/Formlight.Agent.Cli/bin/$Configuration/net11.0/Formlight.Agent.Cli.dll"
    $providers = dotnet $cli providers --settings $config | ConvertFrom-Json
    if ($providers.id -ne 'example' -or (Get-Content $config -Raw).Contains('browser-fixture')) { throw 'Secret or registry mismatch' }
    Save-View $a 'welcome'
    $null = Invoke-Page $a "document.querySelector('.theme').click()"
    Save-View $a 'welcome-alt'
    $null = Invoke-Page $a "document.querySelector('.manage').click()"
    Wait-PageState $a "document.querySelectorAll('.provider-row').length === 1 && document.querySelector('#key').value === ''"
    Save-View $a 'providers'
    $null = Invoke-Page $a "window.panelClosed=false;document.querySelector('.panel').addEventListener('animationend',e=>{if(e.animationName==='panel-out')window.panelClosed=true});true"
    $null = Invoke-Page $a "document.querySelector('.panel header button').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    if (!(Invoke-Page $a 'window.panelClosed')) { throw 'Provider dialog was removed without an exit animation' }
    'PASS login, foreign origin rejection and provider shared with CLI'
    Send-Prompt $a
    Wait-PageState $a "location.pathname.length>30 && !!document.querySelector('.cancel') && !!document.querySelector('.tool')"
    $thread = Invoke-Page $a 'location.href'
    Send-Prompt $a '/btw 正在运行的命令会影响临时追问吗？'
    Wait-PageState $a "document.querySelector('.aside-reply .prose')?.innerText.includes('同时进行') && document.querySelector('.aside-reply footer')?.innerText.includes('费用未知') && document.querySelectorAll('.turn').length===1 && !document.querySelector('.correction') && !!document.querySelector('.cancel')"
    Save-View $a 'aside'
    $null = Invoke-Page $a "document.querySelector('.close-aside').click()"
    Wait-PageState $a "!document.querySelector('.aside-reply') && !!document.querySelector('.queue')"
    'PASS temporary question, separate estimates and fees while a command remains active'
    $b = Open-TestTab $thread
    Wait-PageState $b "!!document.querySelector('.cancel') && !!document.querySelector('.tool')"
    $null = Invoke-BrowserCommand $a Page.navigate @{url='about:blank'}
    $null = Invoke-BrowserCommand $b Page.navigate @{url='about:blank'}
    Wait-PageState $a "location.href==='about:blank'"
    Wait-PageState $b "location.href==='about:blank'"
    $root = Join-Path $fixture.FullName 'demo-project'
    [IO.File]::WriteAllText((Join-Path $root 'release'),'done')
    foreach ($tab in $a,$b) {
        $null = Invoke-BrowserCommand $tab Page.navigate @{url=$thread}
        Wait-PageState $tab "document.querySelectorAll('.tool').length===2 && document.querySelector('.facts')?.innerText.includes('Completed')"
        $null = Invoke-Page $tab "document.querySelector('.tool').open=true"
        Wait-PageState $tab "document.querySelector('.tool')?.innerText.includes('verified')"
    }
    if ([IO.File]::ReadAllText((Join-Path $root 'count')) -ne 'x') { throw 'Replayed work after reconnect' }
    Save-View $a 'conversation'
    'PASS both pages disconnect and recover both tools and the answer without replay'
    $null = Invoke-BrowserCommand $b Emulation.setDeviceMetricsOverride @{width=390;height=840;deviceScaleFactor=1;mobile=$true}
    $null = Invoke-Page $b "document.querySelector('.theme').click()"
    Wait-PageState $b "document.documentElement.scrollWidth <= innerWidth && document.querySelector('.send').getBoundingClientRect().right<=innerWidth"
    Save-View $b 'mobile'
    'PASS mobile layout and theme switch'
    $signal = Join-Path $root release
    Remove-Item -LiteralPath $signal
    Send-Prompt $a
    Wait-PageState $b "!!document.querySelector('.cancel') && document.querySelectorAll('.turn').length===2"
    $old = Invoke-Page $b "document.querySelector('article:last-child').dataset.turn"
    Send-Prompt $b
    Wait-PageState $a "document.querySelector('.correction')?.innerText.includes('等待第 2 次请求送达')"
    [IO.File]::WriteAllText($signal,'done')
    Wait-PageState $a "document.querySelectorAll('.facts').length===2 && document.body.innerText.includes('Skipped')"
    Remove-Item -LiteralPath $signal
    Send-Prompt $a
    Wait-PageState $b "!!document.querySelector('.cancel') && document.querySelector('article:last-child').dataset.turn!=='$old'"
    $null = Invoke-Page $b "document.querySelector('.queue').click()"
    Wait-PageState $b "document.querySelector('.queue').ariaPressed==='true'"
    Send-Prompt $b '停止后保留'
    Wait-PageState $a "!!document.querySelector('.follow-ups')"
    $null = Invoke-Page $a "var draft=document.querySelector('textarea');draft.value='也检查文档';draft.dispatchEvent(new Event('input',{bubbles:true}))"
    Wait-PageState $a "!!document.querySelector('.send:enabled')"
    $null = Invoke-Page $b "document.querySelector('.cancel').click()"
    Wait-PageState $a "document.querySelectorAll('.facts').length===3 && document.querySelector('article:last-child .facts')?.innerText.includes('Cancelled')"
    if (!(Invoke-Page $a "document.querySelector('textarea').value==='也检查文档'")) { throw 'Draft lost at turn boundary' }
    $null = Invoke-Page $a "document.querySelector('.unsent .restore').click()"
    Wait-PageState $a "document.querySelector('textarea').value==='也检查文档\n\n停止后保留'"
    'PASS cross-tab steering, skipped operations and cancellation'
    Send-Prompt $a '整理项目入口'
    Wait-PageState $a "!!document.querySelector('.queue') && !!document.querySelector('article:last-child .tool')"
    $queueTurn = Invoke-Page $a "document.querySelector('article:last-child').dataset.turn"
    $priorCount = Invoke-Page $a "document.querySelectorAll('.turn').length"
    $null = Invoke-Page $a "var area=document.querySelector('textarea');area.value='再看测试';area.dispatchEvent(new Event('input',{bubbles:true}));area.focus()"
    Wait-PageState $a "!!document.querySelector('.queue-shortcut:enabled')"
    $null = Invoke-Page $a "['shiftKey','isComposing','repeat'].every(key=>{area.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',bubbles:true,[key]:true}));return true})"
    $null = Invoke-BrowserCommand $a Input.dispatchKeyEvent @{type='keyDown';key='Enter';code='Enter';windowsVirtualKeyCode=13;modifiers=1}
    $null = Invoke-BrowserCommand $a Input.dispatchKeyEvent @{type='keyUp';key='Enter';code='Enter';windowsVirtualKeyCode=13}
    Wait-PageState $b "document.querySelector('.follow-ups')?.innerText.includes('再看测试')"
    $null = Invoke-Page $b "var existing=document.querySelector('textarea');existing.value='x'.repeat(8190);existing.dispatchEvent(new Event('input',{bubbles:true}))"
    Wait-PageState $b "document.querySelector('.message-limit')?.textContent.includes('还可输入 2 ')"
    $null = Invoke-Page $b "document.querySelector('.follow-ups .withdraw').click()"
    Wait-PageState $b "existing.value==='x'.repeat(8190)+'\n\n再看测试' && !document.querySelector('.follow-ups') && document.querySelector('.send').disabled && document.querySelector('.message-limit.danger')?.innerText.includes('超出 4 ')"
    $null = Invoke-Page $b "existing.value=existing.value.slice(8192);existing.dispatchEvent(new Event('input',{bubbles:true}))"
    Wait-PageState $b "document.querySelector('textarea').value==='再看测试' && !!document.querySelector('.send:enabled')"
    'PASS withdrawing into a long mobile draft preserves both texts, reports overflow and allows editing'
    $null = Invoke-Page $b "document.querySelector('.queue').click()"
    Wait-PageState $b "document.querySelector('.queue').ariaPressed==='true'"
    Send-Prompt $b '再看离线测试'
    Wait-PageState $a "document.querySelector('.follow-ups')?.innerText.includes('再看离线测试')"
    $null = Invoke-Page $a "document.querySelector('.queue').click()"
    Wait-PageState $a "document.querySelector('.queue').ariaPressed==='true'"
    Send-Prompt $a '最后写个总结'
    Wait-PageState $a "document.querySelectorAll('.follow-ups .withdraw').length===2"
    Save-View $a 'queue'
    $null = Invoke-BrowserCommand $b Page.reload
    Wait-PageState $b "document.querySelectorAll('.follow-ups .withdraw').length===2 && document.querySelector('.send').getBoundingClientRect().right<=innerWidth"
    Save-View $b 'queue-mobile'
    [IO.File]::WriteAllText($signal,'done')
    foreach ($tab in $a,$b) {
        Wait-PageState $tab "document.querySelectorAll('.facts').length===$($priorCount + 1) && document.querySelector('article:last-child .user-message').textContent==='再看离线测试\n\n最后写个总结' && !document.querySelector('.cancel')"
        Wait-PageState $tab "document.querySelectorAll('.unsent').length===1 && document.querySelectorAll('article[data-turn=`"$queueTurn`"] .tool').length===2 && !document.querySelector('article[data-turn=`"$queueTurn`"] .correction')"
    }
    'PASS queue hotkey, mouse, withdrawal, reload, single ordered successor and draft recovery'
    $null = Invoke-Page $a "document.querySelector('.manage').click()"
    Wait-PageState $a "document.querySelector('.budget')?.innerText.includes('272000') && document.querySelector('.budget').innerText.includes('128000')"
    $null = Invoke-Page $a "document.querySelector('.budget').click()"
    Wait-PageState $a "!!document.querySelector('.limit input')"
    Wait-PageState $a "document.querySelector('[name=turn-seconds]').value==='1800' && document.querySelector('[name=request-seconds]').value==='600' && document.querySelector('[name=idle-seconds]').value==='180'"
    Wait-PageState $a "document.querySelector('[name=max-requests]').value==='6' && !document.querySelector('[name=max-edit-requests]').value"
    $null = Invoke-Page $a @'
function setRequests(field, value) {
    const input = document.querySelector('[name=' + field + ']');
    input.value = value;
    input.dispatchEvent(new Event('input', {bubbles:true}));
}
setRequests('max-requests', 5);
setRequests('max-edit-requests', 2);
'@
    Wait-PageState $a "document.querySelector('.request-hint').innerText.includes('只能预演')"
    $null = Invoke-Page $a "setRequests('max-edit-requests', 12)"
    Wait-PageState $a "document.querySelector('.request-hint').innerText.includes('问答最多 4 批工具，编辑最多 11 批')"
    Save-View $a 'time-limits'
    $null = Invoke-Page $a "var idle=document.querySelector('[name=idle-seconds]');idle.value=240;idle.dispatchEvent(new Event('change',{bubbles:true}))"
    $null = Invoke-Page $a "var limit=document.querySelector('.limit input[name=output-tokens]');limit.value=4096;limit.dispatchEvent(new Event('change',{bubbles:true}));limit.form.requestSubmit()"
    Wait-PageState $a "document.querySelector('.budget').innerText.includes('4096')"
    $changed = dotnet $cli providers --settings $config | ConvertFrom-Json
    if ($changed.maxRequests -ne 5 -or $changed.maxEditRequests -ne 12) { throw 'CLI did not pick up the Web request limits' }
    $null = Invoke-Page $a "document.querySelector('.panel header button').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    # Verify that a paste beyond the old limits survives Blazor transport and the input budget.
    $null = Invoke-Page $a "var longText = document.querySelector('textarea'); longText.value='partial-report ' + '测试 '.repeat(36000); longText.dispatchEvent(new Event('input',{bubbles:true}));true"
    Wait-PageState $a "!!document.querySelector('.send:enabled')"
    $null = Invoke-Page $a "document.querySelector('.send').click()"
    foreach ($tab in $a,$b) {
        Wait-PageState $tab "!!document.querySelector('.partial') && document.querySelector('article:last-child .facts')?.innerText.includes('4096')"
    }
    $null = Invoke-BrowserCommand $a Page.reload
    Wait-PageState $a "!!document.querySelector('.prose table') && !!document.querySelector('.prose h2') && !!document.querySelector('.prose li strong') && !!document.querySelector('.prose pre code') && !window.injected && !document.querySelector('.prose script')"
    Wait-PageState $a "getComputedStyle(document.querySelector('.prose pre code'),'::before').content.includes('Shell')"
    foreach ($tab in $a,$b) {
        Wait-PageState $tab @'
(() => {
    const [, unknown, cs, cpp] = document.querySelectorAll('.prose pre code');
    return unknown?.childElementCount === 0 && unknown.textContent.includes('<img src=x>') &&
        cs?.querySelector('.hljs-keyword') && !cs.querySelector('file') &&
        cpp?.querySelector('.hljs-string') && cpp.scrollWidth > cpp.clientWidth &&
        document.documentElement.scrollWidth <= innerWidth;
})()
'@
        Test-MessageAlignment $tab
    }
    # At the maximum message width, a scrollbar used to shift both edges by half its width.
    $null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=1800;height=960;deviceScaleFactor=1;mobile=$false}
    Wait-PageState $a "document.querySelector('.composer').offsetWidth===778"
    Test-MessageAlignment $a
    $null = Invoke-BrowserCommand $a Emulation.clearDeviceMetricsOverride
    'PASS aligned composer, highlighted partial code, unknown language fallback and local scrolling'
    Wait-PageState $a "document.querySelector('article:last-child .user-message').textContent.length > 100000"
    $null = Invoke-BrowserCommand $a Page.bringToFront
    # Intercept clipboard writes in the disposable page. Leave the user's system clipboard alone.
    $null = Invoke-Page $a "Object.defineProperty(navigator,'clipboard',{value:{writeText:async text=>window.copied=text}});document.querySelector('.copy-code').click()"
    Wait-PageState $a "window.copied?.trim()==='ctest --preset release-win'"
    $null = Invoke-Page $a "document.querySelectorAll('.copy-code')[2].click()"
    Wait-PageState $a 'window.copied?.includes(''Console.WriteLine($"<file>{path}</file>");'') && !window.copied.includes("hljs")'
    $null = Invoke-Page $a "document.querySelector('article:last-child .copy-answer').click()"
    Wait-PageState $a "window.copied?.includes('项目结构') && window.copied.includes('ctest --preset release-win')"
    $null = Invoke-Page $a "document.documentElement.dataset.theme='light'"
    Save-View $a 'partial'
    $color = Invoke-Page $a "getComputedStyle(document.querySelector('.hljs-keyword')).color"
    $null = Invoke-Page $a "document.querySelector('.theme').click()"
    Wait-PageState $a "getComputedStyle(document.querySelector('.hljs-keyword')).color!=='$color'"
    Save-View $a 'code-dark'
    Save-View $b 'code-mobile'
    'PASS output limit, safe Markdown and partial answer after reload'
    # A small wheel movement leaves the reader close to the end. Opening settings must not pull them back.
    $null = Invoke-BrowserCommand $a Page.bringToFront
    $remaining = '(() => { const v=document.querySelector(".scroll");return v.scrollHeight-v.clientHeight-v.scrollTop })()'
    Wait-PageState $a "$remaining <= 2"
    $wheel = @{type='mouseWheel';x=360;y=290;deltaX=0;deltaY=-40}
    $null = Invoke-BrowserCommand $a Input.dispatchMouseEvent $wheel
    Wait-PageState $a "$remaining >= 38"
    Wait-PageState $a "!!document.querySelector('.jump:not([hidden])')"
    $distance = Invoke-Page $a $remaining
    $null = Invoke-Page $a "document.querySelector('.new').click()"
    Wait-PageState $a "!!document.querySelector('.welcome')"
    $null = Invoke-Page $a "document.querySelector('.thread').click()"
    Wait-PageState $a "!!document.querySelector('.partial') && Math.abs($remaining - $distance) <= 2"
    $null = Invoke-Page $a "document.querySelector('.manage').click()"
    Wait-PageState $a "document.querySelector('.budget')?.innerText.includes('4096')"
    if ([Math]::Abs((Invoke-Page $a $remaining) - $distance) -gt 2) { throw 'Reader position lost on provider panel update' }
    $null = Invoke-Page $a "document.querySelector('.budget').click()"
    Wait-PageState $a "!!document.querySelector('.limit .defaults')"
    Wait-PageState $a "document.querySelector('[name=idle-seconds]').value==='240'"
    Wait-PageState $a "document.querySelector('[name=max-requests]').value==='5' && document.querySelector('[name=max-edit-requests]').value==='12'"
    $null = Invoke-Page $a "document.querySelector('.limit .defaults').click()"
    Wait-PageState $a "document.querySelector('[name=output-tokens]')?.value==='128000'"
    $null = Invoke-Page $a "document.querySelector('.limit').requestSubmit()"
    Wait-PageState $a "!document.querySelector('.limit') && document.querySelector('.budget').innerText.includes('128000')"
    $null = Invoke-Page $a "document.querySelector('.panel header button').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    $saved = dotnet $cli providers --settings $config | ConvertFrom-Json
    if ($saved.maxInputTokens -ne 272000 -or $saved.maxOutputTokens -ne 128000 -or $saved.timeouts.idleSeconds -ne 180) { throw 'Budget mismatch' }
    if ($saved.maxRequests -ne 6 -or $null -ne $saved.maxEditRequests) { throw 'Default request limits were not restored' }
    'PASS per-mode budgets, preview-only warning, CLI parity and reset to shared limits'
    'PASS long paste and restore shared 272000 / 128000 token defaults'
    $wheel.deltaY = 180
    $null = Invoke-BrowserCommand $a Input.dispatchMouseEvent $wheel
    Wait-PageState $a "$remaining <= 2 && document.querySelector('article:last-child .facts').getBoundingClientRect().bottom <= document.querySelector('.compose-area').getBoundingClientRect().top"
    Wait-PageState $a "document.querySelector('.jump').hidden"
    $null = Invoke-BrowserCommand $a Input.dispatchMouseEvent @{type='mouseWheel';x=360;y=290;deltaX=0;deltaY=-300}
    Wait-PageState $a "!!document.querySelector('.jump:not([hidden])')"
    $null = Invoke-Page $a "document.querySelector('.jump').click()"
    Wait-PageState $a "$remaining <= 2 && document.querySelector('.jump').hidden"
    'PASS wheel scroll respects reader position and reaches the last message'
    $null = Invoke-Page $a "document.querySelector('.trash').click()"
    Wait-PageState $a "!!document.querySelector('.confirm')"
    $null = Invoke-Page $a "document.querySelector('.confirm button').click()"
    Wait-PageState $a "!document.querySelector('.confirm') && !!document.querySelector('.thread')"
    $null = Invoke-Page $a "document.querySelector('.trash').click()"
    Wait-PageState $a "!!document.querySelector('.confirm .primary')"
    $null = Invoke-Page $a "document.querySelector('.confirm .primary').click()"
    Wait-PageState $a "!!document.querySelector('.welcome') && !document.querySelector('.thread')"
    Wait-PageState $b "!document.querySelector('.thread') && !document.querySelector('article')"
    if (!(Test-Path -LiteralPath (Join-Path $root 'guide.txt'))) {throw 'Project modified by delete'}
    'PASS cancellation of delete and confirmed removal in both tabs'
    $null = Invoke-Page $a "document.querySelector('.modes button:last-child').click()"
    Wait-PageState $a "document.querySelector('.modes button:last-child')?.getAttribute('aria-pressed')==='true'"
    Send-Prompt $a 'background-build'
    Wait-PageState $a "document.querySelector('.job')?.innerText.includes('BUILD_GATE') && !!document.querySelector('.facts')"
    $thread = Invoke-Page $a 'location.href'
    $job = Invoke-Page $a "document.querySelector('.job').dataset.job"
    $null = Invoke-BrowserCommand $b Page.navigate @{url=$thread}
    Wait-PageState $b "document.querySelector('.job')?.dataset.job==='$job' && !!document.querySelector('.job button')"
    Save-View $a 'running'
    $null = Invoke-BrowserCommand $b Page.bringToFront
    Select-Workspace $b $second
    Send-Prompt $b 'model-check inspect another workspace'
    Wait-PageState $b "document.querySelector('.output')?.textContent.includes('A different entry point.') && !!document.querySelector('.facts')"
    Wait-PageState $a "document.querySelector('.job')?.dataset.job==='$job' && !!document.querySelector('.job button')"
    'PASS same-name workspace in a second tab while the first build retains its original directory'
    foreach ($tab in $a,$b) {
        $null = Invoke-BrowserCommand $tab Page.navigate @{url='about:blank'}
        Wait-PageState $tab "location.href==='about:blank'"
    }
    [IO.File]::WriteAllText((Join-Path $root 'continue'),'release')
    foreach ($tab in $a,$b) {
        $null = Invoke-BrowserCommand $tab Page.navigate @{url=$thread}
        Wait-PageState $tab "document.querySelector('.job')?.dataset.job==='$job' && document.querySelector('.job')?.innerText.includes('BUILD_RELEASED') && !!document.querySelector('.job .success') && !document.querySelector('.job button') && document.documentElement.scrollWidth<=innerWidth"
    }
    $asset = Invoke-Page $a "document.querySelector('.job a:last-child').href"
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $anonymous = [Net.Http.HttpClient]::new($handler)
    try {
        $rejected = $anonymous.GetAsync($asset).GetAwaiter().GetResult()
        if ([int]$rejected.StatusCode -notin 302,401) { throw 'Anonymous artifact access' }
    } finally { $anonymous.Dispose() }
    $null = Invoke-Page $a @'
Promise.all(Array.from(document.querySelectorAll('.job a'), a=>fetch(a.href).then(r=>r.arrayBuffer())))
    .then(([out,err,dll]) => window.gotBuild = new TextDecoder().decode(out).includes('BUILD_RELEASED')
        && new Uint8Array(dll)[0]===77 && new Uint8Array(dll)[1]===90);
true
'@
    Wait-PageState $a "window.gotBuild===true"
    if ([IO.File]::ReadAllText((Join-Path $root 'starts')) -ne 'x') { throw 'Repeated background build' }
    Save-View $a 'completed'
    Save-View $b 'completed-mobile'
    'PASS both tabs rejoin one background build after turn completion, authenticated logs and DLL'
    $null = Invoke-BrowserCommand $a Page.navigate @{url=$url}
    Wait-PageState $a "!!document.querySelector('.welcome')"
    Select-Workspace $a $root -Recent
    Send-Prompt $a '请检查 nurbs-grid.json 中的位置误差、法向夹角和折痕。'
    Wait-PageState $a "!!document.querySelector('.facts') && document.querySelectorAll('.prose tbody tr').length===2"
    $thread = Invoke-Page $a 'location.href'
    $null = Invoke-BrowserCommand $b Page.navigate @{url=$thread}
    $geometry = Get-Content -Raw -LiteralPath (Join-Path $root 'nurbs-grid.json') | ConvertFrom-Json
    foreach ($tab in $a,$b) {
        Wait-PageState $tab "document.querySelectorAll('.prose tbody tr').length===2 && document.documentElement.scrollWidth<=innerWidth"
        $cells = Invoke-Page $tab "Array.from(document.querySelectorAll('.prose td'), td=>td.innerText)"
        if ($cells.Count -ne 8 -or $cells[1] -ne '2.75169E-06 mm' -or $cells[2] -ne '(3.25, 1)' -or
            $cells[5] -ne '1.73358E-05°' -or $cells[6] -ne '(3.25, -1)' -or
            !(Invoke-Page $tab "document.body.innerText.includes('$($geometry.normal.unavailable) 个点')")) {
            throw 'Incorrect recorded OCCT/Slang results'
        }
    }
    Save-View $a 'geometry'
    Save-View $b 'geometry-mobile'
    'PASS recorded OCCT/Slang units, extrema and crease count in desktop and mobile views'
    # Internal navigation keeps the current tab's drafts separate from other conversations and new projects.
    $null = Invoke-BrowserCommand $a Page.bringToFront
    $null = Invoke-Page $a "document.querySelector('.new').click()"
    Wait-PageState $a "!!document.querySelector('.welcome')"
    $null = Invoke-Page $a @'
function typeDraft(value) {
    const input=document.querySelector('textarea');
    input.value=value;
    input.dispatchEvent(new Event('input',{bubbles:true}));
}
typeDraft('本机项目草稿');
'@
    Wait-PageState $a "!!document.querySelector('.send:enabled')"
    Select-Workspace $a $second -Recent -Capture
    Wait-PageState $a "document.querySelector('textarea').value===''"
    $null = Invoke-Page $a "typeDraft('另一个目录的草稿')"
    Wait-PageState $a "!!document.querySelector('.send:enabled')"
    Select-Workspace $a $root -Recent
    Wait-PageState $a "document.querySelector('textarea').value==='本机项目草稿'"
    $null = Invoke-Page $a "document.querySelector('.thread').click()"
    Wait-PageState $a "document.querySelector('textarea').value==='' && !!document.querySelector('.turn') && !document.querySelector('.welcome')"
    $null = Invoke-Page $a "typeDraft('旧对话草稿')"
    Wait-PageState $a "!!document.querySelector('.send:enabled')"
    $null = Invoke-Page $a "document.querySelector('.new').click()"
    Wait-PageState $a "document.querySelector('textarea').value==='本机项目草稿'"
    $null = Invoke-Page $a "document.querySelector('.thread').click()"
    Wait-PageState $a "document.querySelector('textarea').value==='旧对话草稿'"
    if ((Invoke-Page $b "document.querySelector('textarea').value") -ne '') { throw 'Shared an unsent draft across tabs' }
    'PASS independent project and conversation drafts in one tab'
    $null = Invoke-Page $a "document.querySelector('.new').click()"
    Wait-PageState $a "!!document.querySelector('.welcome')"
    $null = Invoke-Page $a "document.querySelector('.modes button:last-child').click()"
    Wait-PageState $a "document.querySelector('.modes button:last-child').getAttribute('aria-pressed')==='true'"
    Send-Prompt $a 'ui-patch 修改入口说明并检查结果'
    Wait-PageState $a "document.querySelectorAll('.tool-group .tool').length===2 && !!document.querySelector('.facts') && !!document.querySelector('.writes')"
    Wait-PageState $a "document.querySelector('[data-call=verify][open]')?.innerText.includes('exit 17') && document.querySelector('.output pre.danger')?.textContent.includes('check wording')"
    Wait-PageState $a "document.querySelector('[data-call=verify] strong')?.textContent.includes('验证') && document.querySelector('.facts')?.innerText.includes('验证通过 0/1') && document.querySelector('.facts .danger')?.textContent.includes('失败 1')"
    Wait-PageState $a "document.querySelector('.context-info progress')?.max===272000"
    Wait-PageState $a "document.querySelectorAll('.writes .file-row').length===1 && document.querySelector('.writes .patch-count').textContent==='+1−1' && document.querySelector('.usage')?.innerText.includes('115')"
    if ((Get-Content -Raw -LiteralPath (Join-Path $root 'guide.txt')).Trim() -ne 'Start at Program.cs.') { throw 'Guide did not change' }
    Save-View $a 'edit'
    $null = Invoke-Page $a "document.querySelector('.toggle-details').click();document.querySelector('.rail .desktop').click()"
    Wait-PageState $a "document.querySelector('.inspector').offsetWidth===0 && document.querySelector('.rail').offsetWidth===0"
    Save-View $a 'focus'
    $null = Invoke-Page $a "document.querySelector('.toggle-details').click();document.querySelector('.show-rail.desktop').click()"
    Wait-PageState $a "document.querySelector('.inspector').offsetWidth>240 && document.querySelector('.rail').offsetWidth>200"
    $null = Invoke-Page $a "document.querySelector('.writes .file-row').click()"
    Wait-PageState $a "!!document.querySelector('[data-call=commit][open] .show-diff') && !document.querySelector('[data-call=commit] .diff') && document.querySelector('[data-call=commit]').innerText.includes('与预演一致')"
    Wait-PageState $a "document.querySelector('[data-call=commit] .diff-coverage')?.innerText.includes('执行端版本核对通过') && document.querySelector('[data-call=commit] .diff-coverage')?.innerText.includes('提交前已发给模型 · 完整差异')"
    $null = Invoke-Page $a "document.querySelector('.show-diff').click()"
    Wait-PageState $a "!!document.querySelector('[data-call=commit][open] .diff .added') && !!document.querySelector('[data-call=commit] .diff .removed') && !document.querySelector('[data-call=preview]').open"
    Save-View $a 'diff'
    $null = Invoke-BrowserCommand $b Page.navigate @{url=(Invoke-Page $a 'location.href')}
    $null = Invoke-BrowserCommand $b Page.bringToFront
    Wait-PageState $b "!!document.querySelector('.writes')"
    $null = Invoke-Page $b "document.querySelector('.open-details').click()"
    Wait-PageState $b "!!document.querySelector('.inspecting') && document.querySelector('.inspector').getBoundingClientRect().right <= innerWidth+1 && document.documentElement.scrollWidth <= innerWidth"
    Save-View $b 'inspector-mobile'
    $null = Invoke-Page $b "document.querySelector('.activity').click()"
    Wait-PageState $b "!document.querySelector('.inspecting') && !!document.querySelector('.tool-group[open] .tool[open]')"
    $null = Invoke-BrowserCommand $b Emulation.setDeviceMetricsOverride @{width=320;height=675;deviceScaleFactor=1;mobile=$true}
    Wait-PageState $b "document.querySelector('.scroll').scrollWidth<=innerWidth && document.querySelector('.send').getBoundingClientRect().right<=innerWidth"
    Save-View $b 'edit-small'
    Wait-PageState $b "document.querySelector('[data-call=verify] strong').getBoundingClientRect().height < 28"
    $null = Invoke-BrowserCommand $b Emulation.setEmulatedMedia @{features=@(@{name='prefers-reduced-motion'; value='reduce'})}
    $null = Invoke-BrowserCommand $b Input.dispatchKeyEvent @{type='keyDown';key='k';code='KeyK';modifiers=2}
    Wait-PageState $b "document.activeElement.matches('.find input') && getComputedStyle(document.querySelector('.rail')).transitionDuration==='0s'"
    $null = Invoke-BrowserCommand $b Input.dispatchKeyEvent @{type='keyUp';key='k';code='KeyK';modifiers=2}
    $null = Invoke-Page $b "document.querySelector('.curtain').click()"
    Wait-PageState $b "!document.querySelector('.expanded')"
    'PASS grouped tool calls, nonzero exit, committed diff, usage and narrow inspector'
    $null = Invoke-BrowserCommand $a Page.bringToFront
    Select-Workspace $a $second -Recent
    Wait-PageState $a "document.querySelector('textarea').value==='另一个目录的草稿'"
    $null = Invoke-Page $a "document.querySelector('.manage').click()"
    Wait-PageState $a "!!document.querySelector('.manage-models')"
    $null = Invoke-Page $a "document.querySelector('.manage-models').click()"
    Wait-PageState $a "!!document.querySelector('.new-model')"
    $null = Invoke-Page $a "document.querySelector('.refresh-models').click()"
    Wait-PageState $a "document.querySelectorAll('.directory-results button').length===2"
    $null = Invoke-Page $a "var filter=document.querySelector('.directory-bar input');filter.value='alter';filter.dispatchEvent(new Event('input',{bubbles:true}))"
    Wait-PageState $a "document.querySelectorAll('.directory-results button').length===1 && document.querySelector('.directory-results button').innerText==='alternate'"
    $null = Invoke-Page $a "document.querySelector('.new-model').click()"
    Wait-PageState $a "!!document.querySelector('[name=model-id]:enabled')"
    $null = Invoke-Page $a "document.querySelector('.directory-results button').click()"
    Wait-PageState $a "document.querySelector('[name=model-id]').value==='alternate' && !document.querySelector('.window-editor button:nth-child(3)').disabled"
    $null = Invoke-Page $a @'
function changeField(name,value,event='change') {
    const field=document.querySelector('[name='+name+']');
    field.value=value;
    field.dispatchEvent(new Event(event,{bubbles:true}));
}
document.querySelector('.capabilities').open=true;
document.querySelector('.window-editor button:nth-child(3)').click();
changeField('currency','USD');
changeField('input-rate',2);
changeField('output-rate',10);
changeField('read-rate',1);
changeField('efforts','none,low,high','input');
'@
    Wait-PageState $a "document.querySelector('.window-editor small').textContent.replace(/[^0-9]/g,'').startsWith('920576128000')"
    Wait-PageState $a "!!document.querySelector('.choice-menu.default-effort [data-value=low]')"
    $null = Invoke-Page $a "document.querySelector('button.default-effort').click()"
    Wait-PageState $a "!!document.querySelector('.default-effort:popover-open')"
    $null = Invoke-Page $a "document.querySelector('.default-effort [data-value=low]').click()"
    Wait-PageState $a "document.querySelector('button.default-effort').dataset.choice==='low'"
    $null = Invoke-Page $a "document.querySelector('.model-editor form').requestSubmit()"
    Wait-PageState $a "document.querySelectorAll('.model-editor > .model-list:not(.directory-results) button').length===3 && !document.querySelector('[name=model-id]:enabled')"
    $null = Invoke-Page $a "document.querySelector('.capabilities').scrollIntoView({block:'center',behavior:'instant'})"
    Save-View $a 'models'
    $null = Invoke-Page $a "document.querySelector('.capabilities summary').click();document.querySelector('.model-presets summary').click()"
    Wait-PageState $a "!!document.querySelector('.model-presets[open] summary .icon') && !document.querySelector('.capabilities').open"
    $null = Invoke-Page $a "changeField('preset-name','审查');changeField('preset-requests',11);changeField('preset-reserve',64000);document.querySelector('.model-presets form').requestSubmit()"
    Wait-PageState $a "document.querySelector('.model-presets summary').innerText.includes('1')"
    $named = dotnet $cli providers --settings $config | ConvertFrom-Json | ForEach-Object { $_ } | Where-Object { $_.preset -eq '审查' }
    if ($named.maxInputTokens -ne 984576 -or $named.maxRequests -ne 11) { throw 'Preset did not inherit the model window' }
    $null = Invoke-Page $a "document.querySelector('.model-presets .model-list button').click();document.querySelector('.model-presets').scrollIntoView({block:'center',behavior:'instant'})"
    Wait-PageState $a "document.querySelector('[name=preset-name]').disabled && document.querySelector('[name=preset-requests]').value==='11' && document.querySelector('.model-presets .window-editor small').textContent.replace(/[^0-9]/g,'').startsWith('98457664000')"
    Wait-PageState $a "document.querySelector('.model-presets summary').clientWidth===document.querySelector('.capabilities summary').clientWidth && document.querySelector('.model-presets form').clientWidth===document.querySelector('.model-editor > form').clientWidth"
    Save-View $a 'preset'
    'PASS model directory search, 1M window, named preset and shared CLI limits'
    $null = Invoke-Page $a "document.querySelector('.panel header button').click()"
    Wait-PageState $a "!!document.querySelector('.choice-menu.model-picker button[data-value*=alternate]') && !document.querySelector('.panel')"
    $null = Invoke-Page $a "document.querySelector('button.model-picker').click()"
    Wait-PageState $a "!!document.querySelector('.model-picker:popover-open')"
    Save-View $a 'model-menu'
    $null = Invoke-Page $a "document.querySelector('.model-picker button[data-value*=alternate]').click()"
    Wait-PageState $a "!!document.querySelector('.choice-menu.effort button[data-value=high]')"
    $null = Invoke-Page $a "document.querySelector('button.effort').click()"
    Wait-PageState $a "!!document.querySelector('.effort:popover-open')"
    Save-View $a 'effort-menu'
    $null = Invoke-Page $a "document.querySelector('.effort button[data-value=high]').click()"
    Wait-PageState $a "document.querySelector('button.effort').dataset.choice==='high'"
    Wait-PageState $a "Array.from(document.querySelectorAll('.toolbar .picker')).every(p=>p.querySelector('.icon:last-child').getBoundingClientRect().left - p.querySelector('.choice-title').getBoundingClientRect().right <= 8)"
    Wait-PageState $a "document.querySelector('.record-turn').getAttribute('aria-pressed')==='false'"
    $null = Invoke-Page $a "document.querySelector('.record-turn').click()"
    Wait-PageState $a "!!document.querySelector('.capture-notice')"
    Send-Prompt $a 'model-check 核实当前项目的入口'
    Wait-PageState $a "document.querySelector('.prose')?.innerText.includes('Received alternate / high') && document.querySelector('.turn-effort')?.innerText==='high'"
    Wait-PageState $a "document.querySelector('.costs')?.innerText.includes('USD') && document.querySelector('.costs').innerText.includes('费用未知')"
    'PASS known request estimate and missing cache usage shown separately'
    if (!(Invoke-Page $a "document.querySelector('.output').textContent.includes('A different entry point.')")) { throw 'Same-name workspace cross-read' }
    $null = Invoke-BrowserCommand $a Page.reload
    Wait-PageState $a "document.querySelector('.turn-effort')?.innerText==='high' && document.querySelector('button.effort')?.dataset.choice===''"
    Send-Prompt $a 'model-check 使用默认设置'
    Wait-PageState $a "document.querySelector('article:last-child .prose')?.innerText.includes('Received alternate / low') && document.querySelector('.turn-effort')?.innerText==='high'"
    Save-View $a 'effort'
    Wait-PageState $a "document.querySelectorAll('article .reasoning:not([open])').length===2 && !document.body.textContent.includes('not-for-display')"
    $null = Invoke-Page $a "document.querySelector('article:last-child .reasoning summary').click()"
    Wait-PageState $a "document.querySelector('article:last-child .reasoning[open]')?.innerText.includes('已核对入口文件')"
    $null = Invoke-Page $a "document.querySelector('article:first-child .request-link').click()"
    Wait-PageState $a "document.querySelectorAll('.effort-report strong').length===3 && [...document.querySelectorAll('.effort-report strong')].every(el=>el.textContent==='high')"
    Wait-PageState $a "document.querySelector('.request-panel').innerText.includes('1,250') && document.querySelector('.request-panel').innerText.includes('87') && document.querySelector('.request-panel progress').max===920576 && document.querySelector('.request-panel').innerText.includes('0.00537')"
    Save-View $a 'diagnostics'
    Wait-PageState $a "document.querySelector('.record-turn').getAttribute('aria-pressed')==='false' && document.querySelectorAll('.budget-grid > div').length===10 && document.querySelector('.recording')?.textContent.includes('A different entry point.')"
    $null = Invoke-Page $a "document.querySelector('.play-recording').click()"
    Wait-PageState $a "document.querySelector('.replay-outcome')?.textContent.includes('吻合') && !document.querySelector('.recording').textContent.includes('browser-fixture')"
    $null = Invoke-Page $a "document.querySelector('.recording').scrollIntoView({block:'center',behavior:'instant'})"
    Save-View $a 'recording'
    $null = Invoke-Page $a "document.querySelector('.request-tabs button').click()"
    Wait-PageState $a "document.querySelector('.effort-report strong:last-child') && document.querySelector('.effort-report').innerText.includes('未回报') && !!document.querySelector('.tool-time')"
    $null = Invoke-Page $a "document.querySelector('.play-recording').click()"
    Wait-PageState $a "document.querySelector('.events')?.innerText.includes('read_file') && document.querySelector('.recording .kv')?.innerText.includes('Completed')"
    $null = Invoke-Page $a "document.querySelector('.delete-recording').click()"
    Wait-PageState $a "document.querySelector('.delete-recording').innerText.includes('确认')"
    $null = Invoke-Page $a "document.querySelector('.delete-recording').click()"
    Wait-PageState $a "!document.querySelector('.recording') && document.querySelector('.request-panel').innerText.includes('未保存录制') && document.querySelectorAll('.turn-effort').length===2"
    'PASS single-turn recording, wire input breakdown, offline event replay and removal without losing the conversation'
    $null = Invoke-Page $a "document.querySelector('.request-panel header button').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    'PASS historical request diagnostics, missing echo, public summary, cache and timing'
    $null = Invoke-Page $a "document.querySelector('.configure-status').click()"
    Wait-PageState $a "!!document.querySelector('.settings .sample')"
    $null = Invoke-Page $a "document.querySelector('.presets button:last-child').click()"
    Wait-PageState $a "document.querySelectorAll('.sample .status-field').length===11"
    $null = Invoke-Page $a "document.querySelector('.field-row[data-field=requests] .move-up').click()"
    Wait-PageState $a "document.querySelector('.sample .status-field').dataset.field==='requests'"
    $null = Invoke-Page $a "document.querySelector('.field-row[data-field=jobs] input').click()"
    Wait-PageState $a "!document.querySelector('.sample [data-field=jobs]')"
    Save-View $a 'status-settings'
    $null = Invoke-Page $a "document.querySelector('.settings .primary').click()"
    Wait-PageState $a "!document.querySelector('.settings') && localStorage.getItem('formlight.status.fields')?.includes('requests')"
    $null = Invoke-BrowserCommand $a Page.reload
    Wait-PageState $a "document.querySelector('.status-line .status-field')?.dataset.field==='requests' && document.querySelector('[data-field=cache]')?.innerText.includes('50%') && !document.querySelector('.status-line [data-field=jobs]')"
    Save-View $a 'diagnostic-layout'
    'PASS status presets, reordering, field visibility and persistence after reload'
    $null = Invoke-BrowserCommand $b Page.navigate @{url=(Invoke-Page $a 'location.href')}
    Wait-PageState $b "!!document.querySelector('.effort') && document.querySelector('.send').getBoundingClientRect().right<=innerWidth"
    Wait-PageState $b "document.querySelector('.send').getBoundingClientRect().right<=document.querySelector('.composer').getBoundingClientRect().right"
    Save-View $b 'effort-mobile'
    Wait-PageState $b "document.querySelector('[data-field=cache]').offsetWidth===0 && !!document.querySelector('[data-field=input]').offsetWidth"
    $null = Invoke-Page $b "document.querySelector('button.effort').click()"
    Wait-PageState $b "!!document.querySelector('.effort:popover-open') && document.querySelector('.effort:popover-open').getBoundingClientRect().right<=innerWidth"
    Save-View $b 'effort-mobile-menu'
    $null = Invoke-BrowserCommand $b Input.dispatchKeyEvent @{type='keyDown';key='Escape';code='Escape';windowsVirtualKeyCode=27}
    $null = Invoke-BrowserCommand $b Input.dispatchKeyEvent @{type='keyUp';key='Escape';code='Escape';windowsVirtualKeyCode=27}
    Wait-PageState $b "!document.querySelector('.choice-menu:popover-open')"
    $null = Invoke-Page $b "document.querySelector('[data-field=input]').click()"
    Wait-PageState $b "!!document.querySelector('.request-panel') && document.documentElement.scrollWidth<=innerWidth"
    Save-View $b 'diagnostics-mobile'
    $null = Invoke-Page $b "document.querySelector('.shade').click()"
    Wait-PageState $b "!document.querySelector('.panel')"
    'PASS same-name checkout, alternate model, per-turn effort, provider default and immutable history'
    $null = Invoke-BrowserCommand $a Page.bringToFront
    $null = Invoke-Page $a "document.querySelector('button.effort').click()"
    Wait-PageState $a "!!document.querySelector('.effort:popover-open')"
    $null = Invoke-Page $a "document.querySelector('.effort button[data-value=high]').click()"
    Wait-PageState $a "document.querySelector('.compact-effort')?.textContent==='high'"
    $null = Invoke-Page $a "document.querySelector('.new').click()"
    Wait-PageState $a "!!document.querySelector('.welcome') && document.querySelector('button.model-picker')?.dataset.choice.includes('demo-model') && !document.querySelector('.effort')"
    Send-Prompt $a 'model-check 新对话使用提供方默认值'
    Wait-PageState $a "document.querySelector('.prose')?.innerText.includes('Received demo-model / omitted')"
    Wait-PageState $b "document.querySelectorAll('.turn-effort').length===2 && document.querySelector('.turn-effort').textContent==='high'"
    'PASS new conversation resets model and effort without changing another tab'
    Wait-PageState $a "!!document.querySelector('.facts')"
    Send-Prompt $a '/compact keep guide.txt'
    Wait-PageState $a "document.querySelector('.checkpoint[open] summary')?.innerText.includes('手动压缩') && document.querySelector('.checkpoint .prose')?.innerText.includes('Program.cs') && document.querySelectorAll('.facts').length===2"
    $null = Invoke-BrowserCommand $a Page.reload
    Wait-PageState $a "document.querySelector('.checkpoint[open]')?.innerText.includes('第 1 轮') && document.querySelectorAll('.tool').length===1"
    Wait-PageState $a "!document.querySelector('.rail').innerText.includes('/compact')"
    Save-View $a 'compact'
    'PASS focused /compact uses one tool-free request and survives reload with the original turn'

    [IO.File]::WriteAllText((Join-Path $fixture.FullName 'AGENTS.md'), 'global-rule')
    $skill = [IO.Directory]::CreateDirectory((Join-Path $second '.agents/skills/inspect'))
    [IO.File]::WriteAllText((Join-Path $second 'AGENTS.md'), 'project-rule')
    [IO.File]::WriteAllText((Join-Path $skill.FullName 'SKILL.md'), "---`nname: inspect`ndescription: Check entry points`n---`ninspect-entry")
    $null = Invoke-Page $a "document.querySelector('.new').click()"
    Wait-PageState $a "!!document.querySelector('.welcome')"
    Select-Workspace $a $second -Recent
    Send-Prompt $a 'skill-check 按项目约定核对程序入口'
    Wait-PageState $a "document.querySelector('.prose')?.innerText.includes('已按项目技能') && !!document.querySelector('.request-link')"
    $null = Invoke-Page $a "document.querySelector('.request-link').click()"
    Wait-PageState $a "document.querySelectorAll('.guide-row').length===4 && document.querySelector('.guidance').innerText.includes('inspect/SKILL.md') && Array.from(document.querySelectorAll('.guide-row strong')).every(el=>Number(el.textContent)>0)"
    $null = Invoke-Page $a "document.querySelector('.guidance').scrollIntoView({block:'center',behavior:'instant'})"
    Save-View $a 'skills'
    $null = Invoke-Page $a "document.querySelector('.request-tabs button').click()"
    Wait-PageState $a "document.querySelectorAll('.guide-row').length===3 && !document.querySelector('.guidance').textContent.includes('SKILL.md')"
    'PASS request diagnostics distinguish indexed skills, global and local rules and the selected skill receipt'

    $null = Invoke-Page $a "document.querySelector('.request-panel header button').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    $null = Invoke-Page $a "document.querySelector('.preferences').click()"
    Wait-PageState $a "document.querySelector('[name=compactAtPercent]')?.placeholder==='80'"
    $null = Invoke-Page $a @'
function setPreference(name, value) {
    const input = document.querySelector('[name='+name+']');
    input.value=value;
    input.dispatchEvent(new Event('change',{bubbles:true}));
}
setPreference('compactAtPercent',72);
setPreference('repeatLimit',3);
'@
    Wait-PageState $a "document.querySelector('[data-setting=compactAtPercent] strong')?.textContent==='72' && document.querySelector('[data-setting=repeatLimit] strong')?.textContent==='3'"
    $null = Invoke-Page $a "document.querySelector('.harness-panel .primary').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    $null = Invoke-Page $a "document.querySelector('.preferences').click()"
    Wait-PageState $a "document.querySelector('[name=compactAtPercent]')?.value==='72'"
    $null = Invoke-Page $a "setPreference('repeatLimit',4)"
    Wait-PageState $a "document.querySelector('[data-setting=repeatLimit] strong')?.textContent==='4'"
    $null = Invoke-Page $a "document.querySelector('.policy-tabs button:last-child').click()"
    Wait-PageState $a "document.querySelector('[name=compactAtPercent]')?.placeholder==='72' && document.querySelector('[name=repeatLimit]')?.placeholder==='4'"
    $null = Invoke-Page $a "setPreference('compactAtPercent',85);setPreference('toolBatchTokens',1024);document.querySelector('[data-field=autoCompact][data-value=开启]').click()"
    Wait-PageState $a "document.querySelector('[data-setting=priorityToolTokens] strong')?.textContent==='1024' && document.querySelector('[data-setting=compactAtPercent] strong')?.textContent==='85'"
    Save-View $a 'preferences'
    $null = Invoke-Page $a "document.querySelector('.harness-panel .primary').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    $null = Invoke-Page $a "document.querySelector('.new').click()"
    Wait-PageState $a "!!document.querySelector('.welcome')"
    Send-Prompt $a 'model-check 使用工作区配置'
    Wait-PageState $a "!!document.querySelector('.request-link') && !!document.querySelector('.facts')"
    $null = Invoke-Page $a "document.querySelector('.request-link').click()"
    Wait-PageState $a "document.querySelector('.request-panel [data-setting=compactAtPercent] strong')?.textContent==='85' && document.querySelector('[data-setting=repeatLimit] small')?.textContent==='全局' && document.querySelector('[data-setting=toolItemTokens] .adjustment')?.textContent.includes('整批工具')"
    $null = Invoke-Page $a "document.querySelector('.policy-report summary').click();document.querySelector('.policy-report').scrollIntoView({block:'start',behavior:'instant'})"
    Save-View $a 'effective'
    $null = Invoke-Page $a "document.querySelector('.request-panel header button').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    $null = Invoke-Page $a "document.querySelector('.preferences').click()"
    Wait-PageState $a "!!document.querySelector('.policy-tabs')"
    $null = Invoke-Page $a "document.querySelector('.policy-tabs button:last-child').click()"
    Wait-PageState $a "document.querySelector('[name=compactAtPercent]')?.value==='85'"
    $null = Invoke-Page $a "document.querySelector('.reset-policy').click()"
    Wait-PageState $a "document.querySelector('[data-setting=compactAtPercent] strong')?.textContent==='72'"
    $null = Invoke-Page $a "document.querySelector('.harness-panel .primary').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    $null = Invoke-BrowserCommand $a Page.reload
    Wait-PageState $a "!!document.querySelector('.request-link')"
    $null = Invoke-Page $a "document.querySelector('.request-link').click()"
    Wait-PageState $a "document.querySelector('[data-setting=compactAtPercent] strong')?.textContent==='85'"
    $saved = Get-Content -Raw -LiteralPath $config | ConvertFrom-Json
    if ($saved.harness.compactAtPercent -ne 72 -or $saved.harness.repeatLimit -ne 4 -or $null -ne $saved.projectHarness) { throw 'Unexpected preferences after reset' }
    'PASS global and workspace preferences, inherited values, model limits, reset and historic turn settings'
    $null = Invoke-Page $a "document.querySelector('.request-panel header button').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    $null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=360;height=740;deviceScaleFactor=1;mobile=$true}
    $null = Invoke-Page $a "document.querySelector('.show-rail.mobile').click()"
    Wait-PageState $a "!!document.querySelector('.expanded .preferences')"
    $null = Invoke-Page $a "document.querySelector('.preferences').click()"
    Wait-PageState $a "!!document.querySelector('.policy-more summary')"
    $null = Invoke-Page $a "document.querySelector('.policy-more summary').click();document.querySelector('.policy-report summary').click()"
    Wait-PageState $a "document.querySelector('.harness-panel').scrollWidth<=document.querySelector('.harness-panel').clientWidth && document.documentElement.scrollWidth<=innerWidth"
    Save-View $a 'preferences-mobile'
    'PASS narrow workspace preferences with expanded skill and history controls'

    $null = Invoke-Page $a "document.querySelector('.shade').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    $null = Invoke-BrowserCommand $a Emulation.clearDeviceMetricsOverride
    $null = Invoke-Page $a "document.querySelector('.new').click()"
    Wait-PageState $a "!!document.querySelector('.welcome')"
    Select-Workspace $a $second -Recent
    $source = [IO.Directory]::CreateDirectory((Join-Path $second '示例 源码'))
    [IO.File]::WriteAllText((Join-Path $source.FullName '应用.cs'), "using Demo;`r`nMyApp.Run();`r`n// 项目入口`r`n// 调用后返回主窗口")
    [IO.File]::WriteAllText((Join-Path $second '应用.cs'), 'not this one')
    $null = Invoke-Page $a "document.querySelector('.composer textarea').focus()"
    $null = Invoke-BrowserCommand $a Input.insertText @{text='@'}
    Wait-PageState $a "!!document.querySelector('.source-path')"
    $null = Invoke-Page $a @'
function matchSource(value) {
    const field = document.querySelector('.source-path');
    field.value = value;
    field.dispatchEvent(new Event('input',{bubbles:true}));
}
matchSource('应用.cs:2-3');
'@
    Wait-PageState $a "document.querySelectorAll('.source-list button').length===2"
    $null = Invoke-Page $a "document.querySelector('.source-list button:last-child').click()"
    Wait-PageState $a "document.querySelector('.source-text')?.value==='MyApp.Run();\n// 项目入口\n'"
    Save-View $a 'source-picker'
    $null = Invoke-Page $a "document.querySelector('.source-text').setSelectionRange(0,11);document.querySelector('.source-selection').click()"
    Wait-PageState $a "document.querySelector('.attachments')?.textContent.includes('片段 11 字符')"
    $sample = (Invoke-BrowserCommand $a Page.captureScreenshot @{format='png';clip=@{x=0;y=0;width=248;height=86;scale=1}}).data
    $null = Invoke-Page $a "window.sampleImage = '$sample'"
    $null = Invoke-Page $a @'
function supplyImage(type, tooBig = false) {
    const bytes = tooBig ? new Uint8Array(4194305) :
        Uint8Array.from(atob(window.sampleImage), c=>c.charCodeAt(0));
    const transfer = new DataTransfer();
    transfer.items.add(new File([bytes], 'demo.png', {type:'image/png'}));
    const event = type === 'drop' ? new DragEvent(type,{bubbles:true,dataTransfer:transfer}) :
        new ClipboardEvent('paste',{bubbles:true,clipboardData:transfer});
    document.querySelector('.composer textarea').dispatchEvent(event);
}
supplyImage('drop',true);
'@
    Wait-PageState $a "document.querySelector('.attachment-error')?.innerText.includes('4 MiB')"
    $null = Invoke-Page $a "supplyImage('paste')"
    Wait-PageState $a "!!document.querySelector('.attachments img') && document.querySelector('.attachment-note').innerText.includes('图片能力未知') && document.querySelector('.send').disabled"
    $null = Invoke-Page $a "document.querySelector('button.model-picker').click()"
    Wait-PageState $a "!!document.querySelector('.model-picker:popover-open')"
    $null = Invoke-Page $a "document.querySelector('.model-picker button[data-value*=alternate]').click()"
    Wait-PageState $a "document.querySelector('.attachment-note')?.innerText.includes('支持图片') && !document.querySelector('.attachment-error')"
    $null = Invoke-Page $a "supplyImage('drop')"
    Wait-PageState $a "document.querySelectorAll('.attachments img').length===2"
    $null = Invoke-Page $a "document.querySelector('.attachments button:last-child').click()"
    Wait-PageState $a "document.querySelectorAll('.attachments img').length===1"
    $null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=360;height=740;deviceScaleFactor=1;mobile=$true}
    Wait-PageState $a "document.querySelector('.send').getBoundingClientRect().right<=innerWidth && document.documentElement.scrollWidth<=innerWidth"
    Wait-PageState $a "document.querySelector('.attachments img')?.naturalWidth===96 && document.querySelector('.attachments button:last-child span').innerText.includes('248 × 86')"
    Save-View $a 'attachments-mobile'
    'PASS same-name Unicode source selection, clipboard and dropped images, model gating and narrow attachment list'
    Send-Prompt $a 'attachment-check 请核对入口和截图。'
    Wait-PageState $a "!!document.querySelector('.facts') && document.querySelectorAll('.prose [data-source]').length===3 && document.querySelectorAll('.sent-attachments small').length===2 && !document.querySelector('.attachments')"
    $null = Invoke-Page $a "document.querySelector('.prose code button').click()"
    Wait-PageState $a "document.querySelectorAll('.source-lines .cited').length===2 && document.querySelector('.source-lines .cited').dataset.line==='2' && document.querySelector('.source-lines').innerText.includes('项目入口') && document.documentElement.scrollWidth<=innerWidth"
    Save-View $a 'citation-mobile'
    $null = Invoke-Page $a "document.querySelector('.shade').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    $null = Invoke-Page $a "document.querySelector('.prose a[data-source]').click()"
    Wait-PageState $a "document.querySelectorAll('.source-lines .cited').length===1 && document.querySelector('.source-lines .cited').innerText==='MyApp.Run();'"
    'PASS real serialized attachment request, cleared draft and workspace-scoped citation previews'

    $null = Invoke-Page $a "document.querySelector('.shade').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    $origin = Invoke-Page $a 'location.href'
    $null = Invoke-BrowserCommand $b Page.navigate @{url=$origin}
    Wait-PageState $b "location.href==='$origin' && !!document.querySelector('.remember') && !!document.querySelector('.sent-attachments')"
    $null = Invoke-Page $b "document.querySelector('.remember').click()"
    Wait-PageState $b "!!document.querySelector('.memory-panel textarea')"
    $null = Invoke-Page $a "document.querySelector('.remember').click()"
    Wait-PageState $a "!!document.querySelector('.memory-panel textarea') && document.documentElement.scrollWidth<=innerWidth"
    $null = Invoke-Page $a @'
function setMemory(text) {
    const box = document.querySelector('.memory-panel textarea');
    box.value = text;
    box.dispatchEvent(new Event('input',{bubbles:true}));
}
setMemory('MEMORY-ONE · 保留此轮的测试范围');
'@
    Wait-PageState $a "!!document.querySelector('.memory-panel .primary:enabled')"
    $null = Invoke-Page $a "document.querySelector('.memory-panel .primary').click()"
    Wait-PageState $a "document.querySelector('.saved-memory small')?.innerText.includes('对话')"
    Wait-PageState $b "document.querySelector('.saved-memory')?.innerText.includes('MEMORY-ONE')"
    $null = Invoke-Page $b "document.querySelector('.shade').click()"
    Wait-PageState $b "!document.querySelector('.panel')"
    $null = Invoke-Page $b "document.querySelector('.thread[aria-current=page] + .trash').click()"
    Wait-PageState $b "document.querySelector('.confirm')?.innerText.includes('1 条记忆')"
    $null = Invoke-Page $a "document.querySelector('.memory-panel .scope-options button:last-child').click();setMemory('MEMORY-SHARED · 使用 Release 运行测试')"
    Wait-PageState $a "!!document.querySelector('.memory-panel .primary:enabled')"
    $null = Invoke-Page $a "document.querySelector('.memory-panel .primary').click()"
    Wait-PageState $a "document.querySelectorAll('.saved-memory').length===2 && document.querySelector('.saved-memory small').innerText.includes('工作区')"
    Save-View $a 'memories-mobile'
    $null = Invoke-Page $b "document.querySelector('.confirm .primary').click()"
    Wait-PageState $b "document.querySelector('.compose-area [role=alert]')?.innerText.includes('记忆已更改') && location.href==='$origin'"
    $null = Invoke-Page $b "document.querySelector('.remember').click()"
    Wait-PageState $b "document.querySelectorAll('.saved-memory').length===2"
    $null = Invoke-Page $a "setMemory('TEMP-NOTE')"
    Wait-PageState $a "!!document.querySelector('.memory-panel .primary:enabled')"
    $null = Invoke-Page $a "document.querySelector('.memory-panel .primary').click()"
    Wait-PageState $b "document.querySelector('.saved-memory')?.innerText.includes('TEMP-NOTE')"
    foreach ($label in '移除','确认移除') {
        Wait-PageState $b "document.querySelector('.saved-memory .forget')?.innerText==='$label'"
        $null = Invoke-Page $b "document.querySelector('.saved-memory .forget').click()"
    }
    Wait-PageState $a "document.querySelectorAll('.saved-memory').length===2 && document.querySelector('.saved-memory').innerText.includes('MEMORY-SHARED')"
    $null = Invoke-Page $b "document.querySelector('.shade').click()"
    'PASS cross-tab memory refresh, stale deletion rejected and removal observed without reopening'
    $null = Invoke-Page $a "document.querySelector('.shade').click()"
    Wait-PageState $a "!document.querySelector('.panel')"
    $null = Invoke-Page $a "document.querySelector('.fork').click()"
    Wait-PageState $a "!!document.querySelector('.fork-panel')"
    $null = Invoke-Page $a "document.querySelector('.fork-panel .primary').click()"
    Wait-PageState $a "location.href!=='$origin' && !!document.querySelector('.fork-parent') && !document.querySelector('.attachments') && !document.querySelector('.sent-attachments')"
    $null = Invoke-BrowserCommand $a Emulation.clearDeviceMetricsOverride
    Send-Prompt $a 'branch-check 继续检查新分支使用的约定'
    Wait-PageState $a "document.querySelectorAll('.turn').length===2 && document.querySelector('article:last-child .prose')?.innerText.includes('只使用共享记忆')"
    Save-View $a 'fork'
    $null = Invoke-Page $a "document.querySelector('.fork-parent').click()"
    Wait-PageState $a "location.href==='$origin' && document.querySelectorAll('.turn').length===1 && !!document.querySelector('.sent-attachments')"
    'PASS explicit memories, branch from a completed turn, current workspace notes and unchanged original'

    $null = Invoke-Page $a "document.querySelector('.new').click()"
    Wait-PageState $a "!!document.querySelector('.welcome')"
    $null = Invoke-Page $a "document.querySelector('.attach').click()"
    Wait-PageState $a "!!document.querySelector('#attach-menu:popover-open')"
    $null = Invoke-Page $a "document.querySelector('.attach-quote').click()"
    Wait-PageState $a "!!document.querySelector('.quote-list button')"
    $null = Invoke-Page $a "Array.from(document.querySelectorAll('.quote-list button')).find(b=>b.innerText.includes('attachment-check')).click()"
    Wait-PageState $a "document.querySelector('.quote-panel .source-text')?.value.includes('guide.txt:1')"
    # Interleave a preview with a source change. The old JS result must not re-enable attachment.
    $null = Invoke-Page $a "document.querySelector('.quote-panel .source-text').setSelectionRange(0,3);document.querySelector('.quote-preview button').click();document.querySelector('.quote-controls .scope-options button').click()"
    Wait-PageState $a "document.querySelector('.quote-panel .source-text')?.value.includes('attachment-check') && !!document.querySelector('.quote-panel .primary:disabled')"
    $null = Invoke-Page $a "document.querySelector('.quote-controls .scope-options button:last-child').click()"
    Wait-PageState $a "document.querySelector('.quote-panel .source-text')?.value.includes('guide.txt:1')"
    $null = Invoke-Page $a @'
var excerpt=document.querySelector('.quote-panel .source-text');
var start=excerpt.value.indexOf('guide.txt:1');
excerpt.focus();
excerpt.setSelectionRange(start,start+11);
true
'@
    $null = Invoke-Page $a "document.querySelector('.quote-preview button').click()"
    Wait-PageState $a "document.querySelector('.quote-preview pre')?.innerText==='guide.txt:1' && document.querySelector('.quote-preview small')?.innerText.includes('11 字符')"
    foreach ($i in 1..3) {
        $null = Invoke-Page $a "excerpt.setSelectionRange(0,$i);true"
        Wait-PageState $a "!document.querySelector('.quote-preview pre') && !!document.querySelector('.quote-panel .primary:disabled')"
        $null = Invoke-Page $a "excerpt.setSelectionRange(start,start+11);document.querySelector('.quote-preview button').click()"
        Wait-PageState $a "document.querySelector('.quote-preview pre')?.textContent==='guide.txt:1' && document.querySelector('.quote-preview small')?.innerText.includes('11 字符')"
    }
    $null = Invoke-Page $a "excerpt.dispatchEvent(new Event('select',{bubbles:true}));true"
    Save-View $a 'conversation-quote'
    $null = Invoke-Page $a "document.querySelector('.quote-panel .primary').click()"
    Wait-PageState $a "!document.querySelector('.panel') && document.querySelector('.quoted')?.title==='guide.txt:1'"
    Send-Prompt $a 'quote-check 仅核对引用的片段'
    Wait-PageState $a "document.querySelector('.prose')?.innerText.includes('已核对所选引用') && !document.querySelector('.attachments')"
    'PASS selected conversation excerpt with source and exact preview sent in one unrelated conversation'

    $null = Invoke-Page $a "document.querySelector('.new').click()"
    Wait-PageState $a "!!document.querySelector('.welcome textarea')"
    $null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=360;height=780;deviceScaleFactor=1;mobile=$true}
    $activeRoot = Invoke-Page $a "document.querySelector('.workspace-picker').title"
    if ($activeRoot -notin $root,$second) { throw 'Unexpected browser fixture workspace' }
    [IO.File]::WriteAllLines((Join-Path $activeRoot 'review.txt'),[string[]]@('入口','配置','测试'))
    Send-Prompt $a 'finish-check 只汇总已取得的证据'
    Wait-PageState $a "document.querySelector('.progress')?.innerText.includes('请求 4/6') && document.querySelector('.progress')?.innerText.includes('执行工具') && document.querySelector('.progress .accent')?.innerText.includes('剩余 2 次') && !!document.querySelector('.finish-early')"
    Wait-PageState $a "document.querySelector('.send').getBoundingClientRect().right<=innerWidth && document.querySelector('.progress time[data-elapsed]') && document.querySelector('[data-field=input]')?.title==='本次输入估算'"
    Wait-PageState $a "['guide-0','guide-1','guide-2'].every(id=>document.querySelector('[data-call='+id+'] summary .success')?.innerText==='Completed')"
    Save-View $a 'finish-active'
    $null = Invoke-Page $a "document.querySelector('.finish-early').click()"
    Wait-PageState $a "document.querySelector('.progress')?.innerText.includes('当前工具完成后总结') && !document.querySelector('.finish-early') && !document.querySelector('.steer:enabled')"
    $null = Invoke-BrowserCommand $a Page.reload
    Wait-PageState $a "document.querySelector('.progress')?.innerText.includes('当前工具完成后总结')"
    [IO.File]::WriteAllText((Join-Path $activeRoot 'finish-ready'),'ok')
    Wait-PageState $a "document.querySelector('.prose')?.innerText.includes('已根据回执收尾') && !!document.querySelector('.hljs-keyword') && document.querySelector('.facts')?.innerText.includes('5 次请求')"
    'PASS finish while executing, 360px request phase, reload, skipped work, summary and completed highlighting'

    $null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=1440;height=960;deviceScaleFactor=1;mobile=$false}
    $null = Invoke-Page $a "document.querySelector('.new').click()"
    Wait-PageState $a "!!document.querySelector('.welcome textarea')"
    Select-Workspace $a (Join-Path $fixture.FullName 'review-example')
    $null = Invoke-Page $a "document.querySelector('.suggestions button:last-child').click()"
    Wait-PageState $a "!!document.querySelector('.review-picker') && !!document.querySelector('.send:enabled')"
    $null = Invoke-Page $a "document.querySelector('.send').click()"
    Wait-PageState $a "document.querySelector('[role=alert]')?.innerText.includes('没有差异')"
    $null = Invoke-Page $a "document.querySelector('.modes button:last-child').click()"
    Wait-PageState $a "!document.querySelector('.review-options')"
    Send-Prompt $a '在临时项目中，用 Bash 修改 Bounds.cs 的数组下标。'
    Wait-PageState $a "document.querySelector('.git-file')?.innerText.includes('来源待核对') && !!document.querySelector('.git-panel summary')"
    $null = Invoke-Page $a "document.querySelector('.git-panel summary').click()"
    Wait-PageState $a "document.querySelector('.git-panel .added')?.innerText.includes('a[a.Length]') && !!document.querySelector('.git-panel .removed')"
    Save-View $a 'git-changes'
    $null = Invoke-Page $a "document.querySelector('.review-mode').click()"
    Wait-PageState $a "!!document.querySelector('button.review-picker')"
    $null = Invoke-Page $a "document.querySelector('button.review-picker').click()"
    Wait-PageState $a "!!document.querySelector('.review-picker:popover-open')"
    Save-View $a 'review-scope'
    $null = Invoke-Page $a "document.querySelector('.review-picker [data-value=base]').click()"
    Wait-PageState $a "!!document.querySelector('.review-options input') && !!document.querySelector('.send:disabled')"
    $reviewThread = Invoke-Page $a 'location.pathname'
    $null = Invoke-Page $a "var branch=document.querySelector('.review-options input');branch.value='main';branch.dispatchEvent(new Event('input',{bubbles:true}));true"
    Wait-PageState $a "!!document.querySelector('.send:enabled')"
    $null = Invoke-Page $a "document.querySelector('.new').click()"
    Wait-PageState $a "!!document.querySelector('.welcome textarea') && !!document.querySelector('.modes button:first-child[aria-pressed=true]')"
    $null = Invoke-Page $a "document.querySelector('.thread[href=`"$reviewThread`"]').click()"
    Wait-PageState $a "location.pathname==='$reviewThread' && document.querySelector('textarea').value.includes('请审查')"
    Wait-PageState $a "document.querySelector('.review-options input')?.value==='main' && document.querySelector('button.review-picker').innerText.includes('相对分支')"
    Save-View $a 'review-draft'
    $null = Invoke-Page $a "document.querySelector('.send').click()"
    Wait-PageState $a "document.querySelector('[role=alert]')?.innerText.includes('没有差异') && document.querySelector('.review-options input')?.value==='main'"
    'PASS branch review draft survives switching conversations and empty comparison'
    $null = Invoke-Page $a "document.querySelector('button.review-picker').click();document.querySelector('.review-picker [data-value=working]').click()"
    Wait-PageState $a "!document.querySelector('.review-options input') && !!document.querySelector('.send:enabled')"
    $null = Invoke-Page $a "document.querySelector('.new').click()"
    Wait-PageState $a "!!document.querySelector('.welcome textarea')"
    $null = Invoke-Page $a "document.querySelector('.thread[href=`"$reviewThread`"]').click()"
    Wait-PageState $a "document.querySelector('button.review-picker')?.innerText.includes('未提交改动') && !!document.querySelector('.send:enabled')"
    $null = Invoke-Page $a "document.querySelector('.send').click()"
    Wait-PageState $a "document.querySelector('.turn:last-child .prose')?.innerText.includes('[P1]') && !!document.querySelector('.review-coverage')"
    Wait-PageState $a "!!document.querySelector('.modes button:first-child[aria-pressed=true]') && document.querySelector('textarea').value===''"
    $null = Invoke-BrowserCommand $a Page.reload
    Wait-PageState $a "document.querySelector('.turn:last-child .prose')?.innerText.includes('Bounds.cs:1') && !!document.querySelector('.review-coverage')"
    $null = Invoke-Page $a "document.querySelector('.review-coverage summary').click()"
    Wait-PageState $a "document.querySelector('.review-coverage')?.innerText.includes('Bounds.cs')"
    $null = Invoke-Page $a "document.querySelector('.scroll').scrollTop=document.querySelector('.scroll').scrollHeight"
    Wait-PageState $a "document.querySelector('.jump').hidden"
    Save-View $a 'review'
    $null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=360;height=780;deviceScaleFactor=1;mobile=$true}
    $null = Invoke-Page $a "document.querySelector('.review-mode').click()"
    Wait-PageState $a "document.querySelector('.send').getBoundingClientRect().right<=innerWidth && !!document.querySelector('.review-options') && document.documentElement.scrollWidth===innerWidth"
    $null = Invoke-Page $a "document.querySelector('.scroll').scrollTop=document.querySelector('.scroll').scrollHeight"
    Wait-PageState $a "document.querySelector('.jump').hidden"
    Save-View $a 'review-mobile'
    'PASS empty review, actual Bash diff, scope selection, read-only review, reload and mobile layout'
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
