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
[IO.File]::WriteAllText((Join-Path $root 'release'),'verified')
foreach ($tab in $a,$b) {
    $null = Invoke-BrowserCommand $tab Page.navigate @{url=$thread}
    Wait-PageState $tab "document.querySelectorAll('.tool').length===2 && document.querySelector('.facts')?.innerText.includes('Completed')"
    $null = Invoke-Page $tab "document.querySelector('.tool[data-call=build]').open=true"
    Wait-PageState $tab "document.querySelector('.tool[data-call=build] .output pre:not(.command,.danger)')?.textContent==='verified' && document.querySelector('.tool[data-call=build] summary .success')?.textContent==='exit 0'"
}
if ([IO.File]::ReadAllText((Join-Path $root 'count')) -ne 'x') { throw 'Replayed work after reconnect' }
Save-View $a 'conversation'
'PASS both pages disconnect and recover both tools and the answer without replay'
$null = Invoke-BrowserCommand $b Emulation.setDeviceMetricsOverride @{width=390;height=840;deviceScaleFactor=1;mobile=$true}
$null = Invoke-Page $b "document.querySelector('.theme').click()"
Wait-PageState $b "document.documentElement.scrollWidth <= innerWidth && document.querySelector('.send').getBoundingClientRect().right<=innerWidth"
Save-View $b 'mobile'
$null = Invoke-Page $b "document.querySelector('.tool[data-call=build] .receipt-meta:not([open]) summary').click()"
Wait-PageState $b "document.querySelector('.receipt-meta[open]')?.innerText.includes('build') && document.documentElement.scrollWidth <= innerWidth"
'PASS mobile layout and theme switch'
$signal = Join-Path $root release
Remove-Item -LiteralPath $signal
Send-Prompt $a
Wait-PageState $b "!!document.querySelector('.cancel') && document.querySelectorAll('.turn').length===2"
$old = Invoke-Page $b "document.querySelector('article:last-child').dataset.turn"
Send-Prompt $b
Wait-PageState $a "document.querySelector('.correction')?.innerText.includes('将随第 2 次请求发送')"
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
$null = Invoke-Page $b "Array.from(document.querySelectorAll('.follow-ups > div:first-child button')).find(b=>b.textContent==='编辑').click()"
Wait-PageState $b "!!document.querySelector('.follow-ups input')"
$null = Invoke-Page $b "var q=document.querySelector('.follow-ups input');q.value='stale edit';q.dispatchEvent(new Event('input',{bubbles:true}))"
$null = Invoke-Page $a "document.querySelector('.follow-ups > div:last-child button[aria-label=上移]').click()"
Wait-PageState $a "document.querySelector('.follow-ups > div:first-child span')?.textContent==='最后写个总结'"
$null = Invoke-Page $b "Array.from(document.querySelectorAll('.follow-ups button')).find(b=>b.textContent==='保存').click()"
Wait-PageState $b "document.querySelector('.compose-area > [role=alert]')?.innerText.includes('队列已变化')"
$null = Invoke-Page $a "document.querySelector('.follow-ups > div:first-child button[aria-label=下移]').click()"
Wait-PageState $a "document.querySelector('.follow-ups > div:first-child span')?.textContent==='再看离线测试'"
'PASS queue reordering and stale edit conflict across two tabs'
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
Wait-PageState $a "document.querySelector('[name=max-requests]').value==='24' && !document.querySelector('[name=max-edit-requests]').value"
Set-PageFields $a @{'max-requests'=5; 'max-edit-requests'=2} input
Wait-PageState $a "document.querySelector('.request-hint').innerText.includes('只能预演')"
Set-PageFields $a @{'max-edit-requests'=12} input
Wait-PageState $a "document.querySelector('.request-hint').innerText.includes('问答最多 4 批工具，编辑最多 11 批')"
Save-View $a 'time-limits'
Wait-PageState $a "document.querySelector('[name=rate-limit-wait]').value==='0'"
Set-PageFields $a @{'idle-seconds'=240; 'output-tokens'=4096; 'rate-limit-wait'=8}
$null = Invoke-Page $a "document.querySelector('.limit').requestSubmit()"
Wait-PageState $a "document.querySelector('.budget').innerText.includes('4096')"
$changed = dotnet $cli providers --settings $config | ConvertFrom-Json
if ($changed.maxRequests -ne 5 -or $changed.maxEditRequests -ne 12 -or $changed.timeouts.maxRateLimitWaitSeconds -ne 8) { throw 'CLI did not pick up the Web request limits' }
$null = Invoke-Page $a "document.querySelector('.panel header button').click()"
Wait-PageState $a "!document.querySelector('.panel')"
# Verify that a paste beyond the old limits survives Blazor transport and the input budget.
[IO.File]::WriteAllText((Join-Path $fixture.FullName 'rate-limit-once'), '')
$null = Invoke-Page $a "var longText = document.querySelector('textarea'); longText.value='partial-report ' + '测试 '.repeat(36000); longText.dispatchEvent(new Event('input',{bubbles:true}));true"
Wait-PageState $a "!!document.querySelector('.send:enabled')"
$null = Invoke-Page $a "document.querySelector('.send').click()"
foreach ($tab in $a,$b) {
    Wait-PageState $tab "!!document.querySelector('.partial') && document.querySelector('article:last-child [role=alert]')?.innerText.includes('4096') && document.querySelector('article:last-child .facts')?.innerText.includes('已收到 1/2 次用量')"
}
$null = Invoke-Page $a "document.querySelector('article:last-child .request-link').click()"
Wait-PageState $a "document.querySelectorAll('.request-tabs button').length===2 && document.querySelector('.request-panel').innerText.includes('请求准备到首次进展') && document.querySelector('.request-panel').innerText.includes('100 / 4,096')"
$null = Invoke-Page $a "document.querySelector('.request-tabs button').click()"
Wait-PageState $a "document.querySelector('.request-panel').innerText.includes('HTTP 429') && document.querySelector('.request-panel').innerText.includes('第 2 次请求重试')"
$null = Invoke-Page $a "document.querySelector('.request-panel').scrollTop=document.querySelector('.request-panel').scrollHeight"
Save-View $a 'rate-limit'
$null = Invoke-Page $a "document.querySelector('.request-panel header button').click()"
Wait-PageState $a "!document.querySelector('.request-panel')"
'PASS an opted-in 429 retry consumes one request, exposes its wait and retains the incomplete reply'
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
Wait-PageState $a "document.querySelector('[name=idle-seconds]').value==='240' && document.querySelector('[name=rate-limit-wait]').value==='8'"
Wait-PageState $a "document.querySelector('[name=max-requests]').value==='5' && document.querySelector('[name=max-edit-requests]').value==='12'"
$null = Invoke-Page $a "document.querySelector('.limit .defaults').click()"
Wait-PageState $a "document.querySelector('[name=output-tokens]')?.value==='128000' && document.querySelector('[name=rate-limit-wait]').value==='0'"
$null = Invoke-Page $a "document.querySelector('.limit').requestSubmit()"
Wait-PageState $a "!document.querySelector('.limit') && document.querySelector('.budget').innerText.includes('128000')"
$null = Invoke-Page $a "document.querySelector('.panel header button').click()"
Wait-PageState $a "!document.querySelector('.panel')"
$saved = dotnet $cli providers --settings $config | ConvertFrom-Json
if ($saved.maxInputTokens -ne 272000 -or $saved.maxOutputTokens -ne 128000 -or $saved.timeouts.idleSeconds -ne 180) { throw 'Budget mismatch' }
if ($saved.maxRequests -ne 24 -or $null -ne $saved.maxEditRequests) { throw 'Default request limits were not restored' }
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
