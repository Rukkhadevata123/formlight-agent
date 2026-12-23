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
[IO.File]::WriteAllText((Join-Path $activeRoot 'finish-ready'),'known-result')
Wait-PageState $a "document.querySelector('.prose')?.innerText.includes('已根据回执收尾') && !!document.querySelector('.hljs-keyword') && document.querySelector('.facts')?.innerText.includes('5 次请求')"
Wait-PageState $a "document.querySelector('.tool[data-call=unused] summary .danger')?.textContent==='Skipped' && document.querySelector('.tool[data-call=held] .output pre:not(.command,.danger)')?.textContent==='known-result'"
'PASS finish while executing, 360px request phase, reload, skipped work, summary and completed highlighting'
