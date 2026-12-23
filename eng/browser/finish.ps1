$null = Invoke-Page $a "document.querySelector('.new').click()"
Wait-PageState $a "!!document.querySelector('.welcome textarea')"
$activeRoot = Invoke-Page $a "document.querySelector('.workspace-picker').title"
if ($activeRoot -notin $root,$second) { throw 'Unexpected browser fixture workspace' }
[IO.File]::WriteAllText((Join-Path $activeRoot 'pages.txt'), 'a1b2' * 2000)
Send-Prompt $a 'paging-check 请核对工具输出中的错误'
Wait-PageState $a "!!document.querySelector('.facts') && document.querySelectorAll('.tool-group:not([open])').length===2 && !!document.querySelector('.tool[open][data-call=page-12]')"
Wait-PageState $a "document.querySelectorAll('.activity').length===4 && document.querySelectorAll('.activity-group').length===2 && document.querySelector('.activity .danger')?.innerText==='Failed'"
if (Invoke-Page $a "document.querySelector('.inspector').getBoundingClientRect().width===0") {
    $null = Invoke-Page $a "document.querySelector('.toggle-details').click()"
}
Save-View $a 'pages'
$null = Invoke-Page $a "document.querySelector('.activity-group').click()"
Wait-PageState $a "document.querySelectorAll('.activity-page').length===12 && document.querySelector('.activity-page').textContent.includes('pages.txt')"
$null = Invoke-Page $a "document.querySelector('.activity-page').click()"
Wait-PageState $a "!!document.querySelector('.tool-group[open] .tool[open][data-call=page-0]') && document.querySelector('.tool[data-call=page-0] .output').textContent.includes('a1b2')"
'PASS 25 output pages collapse around a visible failure, sidebar reveal opens the precise receipt'
$null = Invoke-Page $a "document.querySelector('.new').click()"
Wait-PageState $a "!!document.querySelector('.welcome textarea')"
function Set-FinishTestBudget($Tab, $Expected, $NewLimit) {
    $null = Invoke-Page $Tab "document.querySelector('.manage').click()"
    Wait-PageState $Tab "!!document.querySelector('.budget')"
    $null = Invoke-Page $Tab "document.querySelector('.budget').click()"
    Wait-PageState $Tab "document.querySelector('[name=max-requests]')?.value==='$Expected'"
    Set-PageFields $Tab @{'max-requests'=$NewLimit} input
    $null = Invoke-Page $Tab "document.querySelector('.limit').requestSubmit()"
    Wait-PageState $Tab "!document.querySelector('.limit')"
    $null = Invoke-Page $Tab "document.querySelector('.panel header button').click()"
    Wait-PageState $Tab "!document.querySelector('.panel')"
}
# Deliberately leave two requests at the fourth tool batch to exercise the low-budget warning.
Set-FinishTestBudget $a 24 6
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
[IO.File]::WriteAllText((Join-Path $activeRoot 'finish-ready'),'known-result')
Wait-PageState $a "document.querySelector('.prose')?.innerText.includes('已根据回执收尾') && !!document.querySelector('.hljs-keyword') && document.querySelector('.facts')?.innerText.includes('5 次请求')"
Wait-PageState $a "document.querySelector('.tool[data-call=unused] summary .danger')?.textContent==='Skipped' && document.querySelector('.tool[data-call=held] .output pre:not(.command,.danger)')?.textContent==='known-result'"
$null = Invoke-BrowserCommand $a Emulation.clearDeviceMetricsOverride
Set-FinishTestBudget $a 6 24
'PASS finish while executing, 360px request phase, reload, skipped work, summary and completed highlighting'
