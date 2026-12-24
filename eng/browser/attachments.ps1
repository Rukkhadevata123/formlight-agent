$null = Invoke-Page $a "document.querySelector('.shade').click()"
Wait-PageState $a "!document.querySelector('.panel')"
$null = Invoke-BrowserCommand $a Emulation.clearDeviceMetricsOverride
$null = Invoke-Page $a "document.querySelector('.new').click()"
Wait-PageState $a "!!document.querySelector('.welcome')"
Select-Workspace $a $second -Recent
$source = [IO.Directory]::CreateDirectory((Join-Path $second '示例 源码'))
[IO.File]::WriteAllText((Join-Path $source.FullName '应用.cs'), "using Demo;`r`nMyApp.Run();`r`n// 项目入口`r`n// 调用后返回主窗口")
[IO.File]::WriteAllText((Join-Path $second '应用.cs'), 'not this one')
# An exact name must still be discoverable outside the initial result window.
foreach ($index in 1..201) {
    [IO.File]::WriteAllText((Join-Path $second "sample-$index.cs"), "example")
}
$null = Invoke-Page $a "document.querySelector('.composer textarea').focus()"
$null = Invoke-BrowserCommand $a Input.insertText @{text='@'}
Wait-PageState $a "document.querySelectorAll('.source-list button').length===30 && !document.querySelector('.source-list').innerText.includes('应用.cs')"
$null = Invoke-Page $a @'
function matchSource(value) {
const field = document.querySelector('.source-path');
field.value = value;
field.dispatchEvent(new Event('input',{bubbles:true}));
}
matchSource('sample-2');
matchSource('应用.cs:2-3');
'@
Wait-PageState $a "document.querySelectorAll('.source-list button').length===2 && document.querySelector('.source-list').innerText.includes('示例 源码/应用.cs')"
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
Wait-PageState $a "document.querySelector('[data-call=entry] summary')?.innerText.includes('1 项') && document.querySelector('[data-call=entry] .output')?.textContent.includes('示例 源码/应用.cs:2: MyApp.Run();') && document.documentElement.scrollWidth<=innerWidth"
Save-View $a 'search-mobile'
$null = Invoke-Page $a "document.querySelector('.prose code button').click()"
Wait-PageState $a "document.querySelectorAll('.source-lines .cited').length===2 && document.querySelector('.source-lines .cited').dataset.line==='2' && document.querySelector('.source-lines').innerText.includes('项目入口') && document.documentElement.scrollWidth<=innerWidth"
Save-View $a 'citation-mobile'
$null = Invoke-Page $a "document.querySelector('.shade').click()"
Wait-PageState $a "!document.querySelector('.source-panel')"
$null = Invoke-Page $a "document.querySelector('.prose a[data-source]').click()"
Wait-PageState $a "document.querySelectorAll('.source-lines .cited').length===1 && document.querySelector('.source-lines .cited').innerText==='MyApp.Run();'"
'PASS real serialized attachment request, cleared draft and workspace-scoped citation previews'

$null = Invoke-Page $a "document.querySelector('.shade').click()"
Wait-PageState $a "!document.querySelector('.source-panel')"
$origin = Invoke-Page $a 'location.href'
$null = Invoke-BrowserCommand $b Page.navigate @{url=$origin}
Wait-PageState $b "location.href==='$origin' && !!document.querySelector('.remember') && !!document.querySelector('.sent-attachments')"
$null = Invoke-Page $b "document.querySelector('.remember').click()"
Wait-PageState $b "!!document.querySelector('.memory-panel textarea')"
$null = Invoke-Page $a "document.querySelector('.remember').click()"
Wait-PageState $a "!!document.querySelector('.memory-panel textarea') && !!document.querySelector('.candidate-memory') && document.documentElement.scrollWidth<=innerWidth"
$null = Invoke-Page $a "document.querySelector('.candidate-memory .confirm-candidate').click()"
Wait-PageState $a "document.querySelectorAll('.saved-memory').length===1 && !document.querySelector('.candidate-memory')"
Wait-PageState $b "document.querySelectorAll('.saved-memory').length===1"
# Modify linked file on disk -> memory becomes stale (需复核) -> reverify clears staleness.
[IO.File]::WriteAllText((Join-Path $source.FullName '应用.cs'), "using Demo;`r`nMyApp.Run();`r`n// 项目入口已更新`r`n// 调用后返回主窗口")
$null = Invoke-Page $a "document.querySelector('.memory-panel header button').click()"
Wait-PageState $a "!document.querySelector('.panel')"
$null = Invoke-Page $a "document.querySelector('.remember').click()"
Wait-PageState $a "document.querySelector('.saved-memory[data-stale=true]')?.innerText.includes('需复核') && !!document.querySelector('.reverify-memory')"
Save-View $a 'memory-stale-mobile'
$null = Invoke-Page $a "document.querySelector('.reverify-memory').click()"
Wait-PageState $a "document.querySelectorAll('.saved-memory[data-stale=true]').length===0"
# Disable and re-enable memory, then remove the candidate-created note so the subsequent counts stay deterministic.
$null = Invoke-Page $a "document.querySelector('.saved-memory .toggle-memory').click()"
Wait-PageState $a "document.querySelector('.saved-memory')?.dataset.enabled==='false' && document.querySelector('.saved-memory')?.innerText.includes('已停用')"
$null = Invoke-Page $a "document.querySelector('.saved-memory .toggle-memory').click()"
Wait-PageState $a "document.querySelector('.saved-memory')?.dataset.enabled==='true'"
foreach ($label in '移除','确认移除') {
    Wait-PageState $a "document.querySelector('.saved-memory .forget')?.innerText==='$label'"
    $null = Invoke-Page $a "document.querySelector('.saved-memory .forget').click()"
}
Wait-PageState $a "document.querySelectorAll('.saved-memory').length===0"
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
'PASS cross-tab memory refresh, candidate confirm, staleness re-verify, enable/disable, stale deletion rejected and removal observed without reopening'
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
# Jump directly from request diagnostics of the forked turn back to the memory source conversation!
$null = Invoke-Page $a "document.querySelector('article:last-child .request-link').click()"
Wait-PageState $a "!!document.querySelector('.request-panel .memory-source-jump')"
Save-View $a 'request-memory'
$null = Invoke-Page $a "document.querySelector('.request-panel .memory-source-jump').click()"
Wait-PageState $a "location.href==='$origin' && document.querySelectorAll('.turn').length===1 && !!document.querySelector('.sent-attachments')"
'PASS explicit memories, branch from a completed turn, request-to-memory source jump, current workspace notes and unchanged original'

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
