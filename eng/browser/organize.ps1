# Verify sidebar rename/pin/archive/restore, two-tab conflict, full-text search & cross-page jump,
# same-conversation tool-receipt quoting, deletion invalidation, and safe Markdown/JSONL export.
$null = Invoke-BrowserCommand $a Page.bringToFront
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=1440;height=960;deviceScaleFactor=1;mobile=$false}
$null = Invoke-BrowserCommand $b Emulation.setDeviceMetricsOverride @{width=1440;height=960;deviceScaleFactor=1;mobile=$false}
$null = Invoke-Page $a "document.querySelector('.new').click()"
Wait-PageState $a "!!document.querySelector('.welcome textarea')"
Select-Workspace $a $root -Recent

# Seed a 14-turn conversation (exceeding PageSize=12) whose Turn 1 reads a Chinese path with emoji output and recording.
$null = Invoke-Page $a "document.querySelector('.turn-options').click()"
Wait-PageState $a "!!document.querySelector('#turn-options-menu:popover-open')"
$null = Invoke-Page $a "document.querySelector('.record-turn').click()"
Wait-PageState $a "document.querySelector('.record-turn')?.ariaPressed==='true'"
$null = Invoke-Page $a "document.querySelector('#turn-options-menu')?.hidePopover()"
Send-Prompt $a 'organize-seed 请核对中文路径与工具结果'
Wait-PageState $a "document.querySelectorAll('.turn').length===1 && document.querySelector('.facts')?.innerText.includes('Completed')"
$mainUrl = Invoke-Page $a 'location.href'
$mainId = ([uri]$mainUrl).AbsolutePath.Trim('/')
for ($n = 2; $n -le 14; $n++) {
    Send-Prompt $a "organize-step 第 $n 轮记录"
    $expectedVisible = [Math]::Min(12, $n)
    Wait-PageState $a "document.querySelectorAll('.turn').length===$expectedVisible && document.querySelectorAll('.facts').length===$expectedVisible && document.querySelector('article:last-child .user-message')?.textContent.includes('第 $n 轮记录')"
}
Wait-PageState $a "document.querySelectorAll('.turn').length===12 && !!document.querySelector('.earlier')"

# Seed a second conversation that will share the exact same custom title.
$null = Invoke-Page $a "document.querySelector('.new').click()"
Wait-PageState $a "!!document.querySelector('.welcome textarea')"
Send-Prompt $a 'organize-twin 核对第二个同名对话'
Wait-PageState $a "document.querySelectorAll('.turn').length===1 && document.querySelector('.facts')?.innerText.includes('Completed')"
$twinUrl = Invoke-Page $a 'location.href'
$twinId = ([uri]$twinUrl).AbsolutePath.Trim('/')

# Two-tab rename conflict on $mainId, then pin, same-title rename on $twinId, and reload persistence.
$null = Invoke-BrowserCommand $a Page.navigate @{url=$mainUrl}
$null = Invoke-BrowserCommand $b Page.navigate @{url=$mainUrl}
Wait-PageState $a "location.href==='$mainUrl' && document.querySelectorAll('.turn').length===12"
Wait-PageState $b "location.href==='$mainUrl' && document.querySelectorAll('.turn').length===12"
# Context selection is separate from sidebar pinning.
foreach ($choice in 'PinAnswer','Exclude','Auto') {
    $null = Invoke-Page $a "document.querySelector('article:last-child button.history-choice').click()"
    Wait-PageState $a "!!document.querySelector('.history-choice:popover-open')"
    if ($choice -eq 'PinAnswer') {
        Wait-PageState $a "(() => { const items = Array.from(document.querySelectorAll('.history-choice:popover-open button')); return items.length === 5 && items.every((b, i) => { const r = b.getBoundingClientRect(); const c = b.querySelector('span')?.getBoundingClientRect(); return c && r.height >= c.height && c.top >= r.top - 1 && c.bottom <= r.bottom + 1 && (i === 0 || r.top >= items[i - 1].getBoundingClientRect().bottom - 1); }); })()"
    }
    $null = Invoke-Page $a "document.querySelector('.history-choice:popover-open [data-value=$choice]').click()"
    foreach ($tab in $a,$b) {
        Wait-PageState $tab "document.querySelector('article:last-child button.history-choice')?.dataset.choice==='$choice'"
    }
}
'PASS context pins, exclusions and reset synchronize across tabs'
$null = Invoke-Page $a "document.querySelector('.thread[aria-current=page] ~ .thread-more').click()"
$null = Invoke-Page $b "document.querySelector('.thread[aria-current=page] ~ .thread-more').click()"
Wait-PageState $a "!!document.querySelector('.thread-manage-panel [name=thread-title]')"
Wait-PageState $b "!!document.querySelector('.thread-manage-panel [name=thread-title]')"
Wait-PageState $a "document.querySelector('.thread-manage-meta').innerText.includes('organize-step')"
Set-PageFields $a @{'thread-title'='同名专题'} input
$null = Invoke-Page $a "document.querySelector('.rename-form').requestSubmit()"
Wait-PageState $a "document.querySelector('.thread[aria-current=page] span')?.textContent==='同名专题'"
Wait-PageState $b "document.querySelector('.thread[aria-current=page] span')?.textContent==='同名专题'"
Set-PageFields $b @{'thread-title'='旧标签冲突名称'} input
$null = Invoke-Page $b "document.querySelector('.rename-form').requestSubmit()"
Wait-PageState $b "document.querySelector('.manage-conflict[role=alert]')?.innerText.includes('其他标签页更新')"
$null = Invoke-Page $b "document.querySelector('.sync-thread').click()"
Wait-PageState $b "document.querySelector('.thread-manage-panel [name=thread-title]')?.value==='同名专题' && !document.querySelector('.manage-conflict')"
$null = Invoke-Page $b "document.querySelector('.shade').click()"
Wait-PageState $b "!document.querySelector('.panel')"

$null = Invoke-Page $a "document.querySelector('.toggle-pin').click()"
Wait-PageState $a "!!document.querySelector('.group-pinned') && document.querySelector('.thread-row.pinned .thread')?.getAttribute('href')==='/$mainId'"
Save-View $a 'organize-manage'
$null = Invoke-Page $a "document.querySelector('.shade').click()"
Wait-PageState $a "!document.querySelector('.panel')"

# Rename $twinId to the exact same display name "同名专题".
$null = Invoke-Page $a "document.querySelector('.thread[href=`"/$twinId`"] ~ .thread-more').click()"
Wait-PageState $a "!!document.querySelector('.thread-manage-panel [name=thread-title]')"
Set-PageFields $a @{'thread-title'='同名专题'} input
$null = Invoke-Page $a "document.querySelector('.rename-form').requestSubmit()"
Wait-PageState $a "document.querySelector('.thread[href=`"/$twinId`"] span')?.textContent==='同名专题'"
$null = Invoke-Page $a "document.querySelector('.shade').click()"
Wait-PageState $a "!document.querySelector('.panel')"

# Reload and confirm custom title, pin order, and turn count persist.
$null = Invoke-BrowserCommand $a Page.reload
Wait-PageState $a "document.querySelector('.thread-row.pinned .thread')?.getAttribute('href')==='/$mainId' && document.querySelector('.thread-row.pinned .thread span')?.textContent==='同名专题' && document.querySelectorAll('.turn').length===12 && !!document.querySelector('.earlier')"
'PASS two-tab rename conflict, same-title naming, pinning and reload persistence'

# Full-text search from the other conversation, on-demand full read, and cross-page jump to Turn 1.
$null = Invoke-BrowserCommand $a Page.navigate @{url=$twinUrl}
Wait-PageState $a "location.href==='$twinUrl' && document.querySelectorAll('.turn').length===1"
$null = Invoke-Page $a @'
function searchRail(term) {
    const box = document.querySelector('.find input');
    box.value = term;
    box.dispatchEvent(new Event('input', {bubbles: true}));
}
searchRail('同名专题');
'@
Wait-PageState $a "new Set(Array.from(document.querySelectorAll('.search-hit')).map(e=>e.dataset.conversation)).size>=2"
$null = Invoke-Page $a "searchRail('示例 源码/检索目标.cs')"
Wait-PageState $a "Array.from(document.querySelectorAll('.search-hit')).some(e=>e.innerText.includes('路径') && e.innerText.includes('cn-read'))"
$null = Invoke-Page $a "searchRail('🚀 跨页工具结果')"
Wait-PageState $a "Array.from(document.querySelectorAll('.search-hit')).some(e=>e.querySelector('.search-badge')?.textContent==='工具结果' && e.innerText.includes('cn-read') && e.dataset.sequence==='1')"
$null = Invoke-Page $a "Array.from(document.querySelectorAll('.search-hit')).find(e=>e.querySelector('.search-badge')?.textContent==='工具结果' && e.dataset.sequence==='1').querySelector('.hit-read').click()"
Wait-PageState $a "document.querySelector('.search-preview-panel .search-full-text')?.textContent.includes('TargetModule')"
Save-View $a 'search-preview'
$null = Invoke-Page $a "document.querySelector('.preview-jump').click()"
Wait-PageState $a "location.href==='$mainUrl' && document.querySelectorAll('.turn').length===14 && !document.querySelector('.earlier') && document.querySelector('[data-call=cn-read]')?.open===true"
$null = Invoke-Page $a "document.querySelector('.clear-search')?.click()"
'PASS same-title search disambiguation, Chinese path & emoji tool hits, on-demand read and cross-page jump'

# Single-record tool-receipt quote inside the SAME conversation (with UTF-16 emoji boundary).
$null = Invoke-Page $a "document.querySelector('[data-call=cn-read] .quote-tool').click()"
Wait-PageState $a "document.querySelector('.quote-panel .source-text')?.value.includes('🚀 跨页工具结果') && document.querySelector('.quote-panel')?.innerText.includes('当前对话')"
$null = Invoke-Page $a @'
var qbox = document.querySelector('.quote-panel .source-text');
var pos = qbox.value.indexOf('🚀 跨页工具结果');
qbox.focus();
qbox.setSelectionRange(pos, pos + '🚀 跨页工具结果'.length);
document.querySelector('.quote-preview button').click();
true
'@
Wait-PageState $a "document.querySelector('.quote-preview pre')?.textContent==='🚀 跨页工具结果' && document.querySelector('.quote-preview small')?.innerText.includes('9 字符')"
Save-View $a 'tool-quote'
$null = Invoke-Page $a "document.querySelector('.quote-panel .primary').click()"
Wait-PageState $a "!document.querySelector('.panel') && document.querySelector('.attachments .quoted')?.title==='🚀 跨页工具结果'"
Send-Prompt $a 'organize-tool-quote 核对同对话工具回执'
Wait-PageState $a "document.querySelectorAll('.turn').length===15 && document.querySelector('article:last-child .prose')?.innerText.includes('已核对同对话工具回执引用') && document.querySelector('.thread[aria-current=page] span')?.textContent==='同名专题'"
'PASS same-conversation single-record emoji tool-receipt quote'

# Deletion semantics: Tab B holds an unsent quote and an open search preview for $twinId while Tab A deletes $twinId.
$null = Invoke-BrowserCommand $b Page.navigate @{url=$url}
Wait-PageState $b "!!document.querySelector('.welcome')"
Select-Workspace $b $root -Recent
$null = Invoke-Page $b "document.querySelector('.attach').click()"
Wait-PageState $b "!!document.querySelector('#attach-menu:popover-open')"
$null = Invoke-Page $b "document.querySelector('.attach-quote').click()"
Wait-PageState $b "!!document.querySelector('.quote-list button')"
$twinShort = $twinId.Substring(0, 8)
$null = Invoke-Page $b "Array.from(document.querySelectorAll('.quote-list button')).find(b=>b.innerText.includes('$twinShort')).click()"
Wait-PageState $b "document.querySelector('.quote-panel .source-text')?.value.includes('同名对话的另一条结果')"
$null = Invoke-Page $b "document.querySelector('.quote-preview button:nth-child(2)').click()"
Wait-PageState $b "!!document.querySelector('.quote-panel .primary:enabled')"
$null = Invoke-Page $b "document.querySelector('.quote-panel .primary').click()"
Wait-PageState $b "!document.querySelector('.panel') && !!document.querySelector('.attachments .quoted')"
$null = Invoke-Page $b @'
var bf = document.querySelector('.find input');
bf.value = '🎯 第二个同名对话';
bf.dispatchEvent(new Event('input', {bubbles: true}));
'@
Wait-PageState $b "document.querySelector('.search-hit')?.dataset.conversation==='$twinId'"
$null = Invoke-Page $b "document.querySelector('.search-hit .hit-read').click()"
Wait-PageState $b "document.querySelector('.search-preview-panel .search-full-text')?.textContent.includes('🎯 第二个同名对话')"

# Delete $twinId in Tab A.
$null = Invoke-Page $a "document.querySelector('.thread[href=`"/$twinId`"] + .trash').click()"
Wait-PageState $a "!!document.querySelector('.confirm .primary:enabled')"
$null = Invoke-Page $a "document.querySelector('.confirm .primary').click()"
Wait-PageState $a "!document.querySelector('.thread[href=`"/$twinId`"]')"

# Tab B's open search preview cannot re-fetch deleted text, search hits are revoked, and unsent quote is invalidated.
$null = Invoke-Page $b "document.querySelector('.preview-reload').click()"
Wait-PageState $b "document.querySelector('.search-preview-panel [role=alert]')?.innerText.includes('已删除')"
$null = Invoke-Page $b "document.querySelector('.shade').click()"
Wait-PageState $b "!document.querySelector('.panel') && !document.querySelector('.search-hit')"
$null = Invoke-Page $b "document.querySelector('.clear-search')?.click()"
Wait-PageState $b "!!document.querySelector('.attachments .invalid-quote') && document.querySelector('.attachment-error')?.innerText.includes('已删除') && document.querySelector('.send').disabled"
$null = Invoke-Page $b "document.querySelector('.attachments .invalid-quote').click()"
Wait-PageState $b "!document.querySelector('.attachments')"
'PASS deletion revokes search, blocks old segment re-reads and invalidates unsent quotes'

# Export scope preview, sensitive-info warning, and real Markdown + JSONL download verification.
$null = Invoke-Page $a "document.querySelector('.export-thread').click()"
Wait-PageState $a "document.querySelector('.export-panel')?.innerText.includes('15 轮对话') && document.querySelector('.export-warning')?.innerText.includes('敏感信息')"
Save-View $a 'export-panel'
$mdResult = (Invoke-BrowserCommand $a Runtime.evaluate @{
    expression = "fetch(document.querySelector('.export-download').getAttribute('href')).then(async r => ({status: r.status, text: await r.text(), url: r.url}))"
    awaitPromise = $true
    returnByValue = $true
}).result.value
if ($mdResult.status -ne 200 -or $mdResult.text -notmatch '# 同名专题' -or $mdResult.text -notmatch '示例 源码/检索目标\.cs' -or $mdResult.text -notmatch '🚀 跨页工具结果') {
    throw "Markdown export missing expected content (status=$($mdResult.status), url=$($mdResult.url))."
}
if ($mdResult.text -match 'not-for-display|已核对入口文件与请求参数|browser-fixture') {
    throw 'Markdown export leaked private reasoning, encrypted content or fixture credentials.'
}
$null = Invoke-Page $a "document.querySelector('.format-jsonl').click()"
Wait-PageState $a "document.querySelector('.export-download')?.getAttribute('href')?.includes('format=jsonl')"
$jsonlResult = (Invoke-BrowserCommand $a Runtime.evaluate @{
    expression = "fetch(document.querySelector('.export-download').getAttribute('href')).then(async r => ({status: r.status, text: await r.text()}))"
    awaitPromise = $true
    returnByValue = $true
}).result.value
if ($jsonlResult.status -ne 200) { throw "JSONL export returned status $($jsonlResult.status)." }
$jsonlLines = $jsonlResult.text.Trim().Split("`n")
if ($jsonlLines.Count -ne 16) { throw "Expected 16 JSONL lines (1 header + 15 turns), got $($jsonlLines.Count)." }
$headerObj = $jsonlLines[0] | ConvertFrom-Json
$turn1Obj = $jsonlLines[1] | ConvertFrom-Json
if ($headerObj.type -ne 'conversation' -or $headerObj.title -ne '同名专题' -or $turn1Obj.tools[0].output -notmatch '🚀 跨页工具结果') {
    throw 'JSONL export header or turn tool output mismatch.'
}
if ($jsonlResult.text -match 'not-for-display|已核对入口文件与请求参数|browser-fixture') {
    throw 'JSONL export leaked forbidden private data.'
}
$null = Invoke-Page $a "document.querySelector('.shade').click()"
Wait-PageState $a "!document.querySelector('.panel')"
'PASS export scope warning and safe Markdown & JSONL downloads'

# Archive, mobile 360px layout check, restore, delete, and verify 404 on deleted export.
$null = Invoke-Page $a "document.querySelector('.thread[aria-current=page] ~ .thread-more').click()"
Wait-PageState $a "!!document.querySelector('.toggle-archive')"
$null = Invoke-Page $a "document.querySelector('.toggle-archive').click()"
Wait-PageState $a "document.querySelector('.toggle-archive')?.innerText.includes('恢复对话')"
$null = Invoke-Page $a "document.querySelector('.shade').click()"
Wait-PageState $a "!document.querySelector('.panel') && !!document.querySelector('.archived-pill') && !!document.querySelector('.archived-banner .restore-thread') && document.querySelector('.rail-archived-toggle')?.innerText.includes('已归档 (1)')"
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=360;height=780;deviceScaleFactor=1;mobile=$true}
Wait-PageState $a "document.documentElement.scrollWidth<=innerWidth"
Save-View $a 'archived-mobile'
$null = Invoke-Page $a "document.querySelector('.export-thread').click()"
Wait-PageState $a "!!document.querySelector('.export-panel') && document.documentElement.scrollWidth<=innerWidth"
Save-View $a 'export-mobile'
$null = Invoke-Page $a "document.querySelector('.shade').click()"
Wait-PageState $a "!document.querySelector('.panel')"
$null = Invoke-Page $a "document.querySelector('.restore-thread').click()"
Wait-PageState $a "!document.querySelector('.archived-banner') && !!document.querySelector('.composer textarea') && document.querySelectorAll('.turn').length===15"
$null = Invoke-BrowserCommand $a Emulation.clearDeviceMetricsOverride
$null = Invoke-Page $a "document.querySelector('.thread[aria-current=page] + .trash').click()"
Wait-PageState $a "!!document.querySelector('.confirm .primary:enabled')"
$null = Invoke-Page $a "document.querySelector('.confirm .primary').click()"
Wait-PageState $a "!!document.querySelector('.welcome') && !document.querySelector('.thread[href=`"/$mainId`"]')"
$deletedExport = (Invoke-BrowserCommand $a Runtime.evaluate @{
    expression = "fetch('/export/${mainId}?format=markdown').then(r => r.status)"
    awaitPromise = $true
    returnByValue = $true
}).result.value
if ($deletedExport -ne 404) { throw "Deleted conversation export returned $deletedExport instead of 404." }
'PASS archive, 360px mobile layout, restore, sequence stability and 404 on deleted export'
