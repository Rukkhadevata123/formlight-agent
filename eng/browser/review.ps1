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
Wait-PageState $a "!!document.querySelector('.inspector-tab[data-tab=changes] small')"
$null = Invoke-Page $a "document.querySelector('.inspector-tab[data-tab=changes]').click()"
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
$hold = Join-Path $fixture.FullName 'hold-review'
[IO.File]::WriteAllText($hold,'')
$null = Invoke-Page $a "document.querySelector('.send').click()"
Wait-PageState $a "!!document.querySelector('.queue')"
$null = Invoke-Page $a "document.querySelector('.queue').click()"
Wait-PageState $a "document.querySelector('.queue').ariaPressed==='true'"
Send-Prompt $a '继续审查边界条件'
Wait-PageState $a "!!document.querySelector('.follow-ups')"
$null = Invoke-Page $a "document.querySelector('.cancel').click()"
Wait-PageState $a "!!document.querySelector('.unsent .restore:enabled')"
Remove-Item -LiteralPath $hold
$null = Invoke-Page $a "document.querySelector('.unsent .restore').click()"
Wait-PageState $a "document.querySelector('textarea').value==='继续审查边界条件'"
if (!(Invoke-Page $a "document.querySelector('.review-mode').ariaPressed==='true'")) { throw 'Restoring the review granted ordinary tools' }
$null = Invoke-Page $a "document.querySelector('.send').click()"
Wait-PageState $a "document.querySelector('.turn:last-child .prose')?.innerText.includes('[P1]') && !!document.querySelector('.review-coverage')"
Wait-PageState $a "!!document.querySelector('.modes button:first-child[aria-pressed=true]') && document.querySelector('textarea').value===''"
$null = Invoke-BrowserCommand $a Page.reload
Wait-PageState $a "document.querySelector('.turn:last-child .prose')?.innerText.includes('Bounds.cs:1') && !!document.querySelector('.review-coverage')"
$null = Invoke-Page $a "document.querySelector('.turn:last-child .review-coverage summary').click()"
Wait-PageState $a "document.querySelector('.turn:last-child .review-coverage')?.innerText.includes('Bounds.cs')"
$null = Invoke-Page $a "document.querySelector('.scroll').scrollTop=document.querySelector('.scroll').scrollHeight"
Wait-PageState $a "document.querySelector('.jump').hidden"
Save-View $a 'review'
$turns = Invoke-Page $a "document.querySelectorAll('.turn').length"
$otherReview = Open-TestTab ($url.TrimEnd('/') + $reviewThread)
Wait-PageState $otherReview "!!document.querySelector('.continue-turn')"
$null = Invoke-Page $a "document.querySelector('.continue-turn').click()"
Wait-PageState $a "document.querySelector('textarea').value==='继续' && !!document.querySelector('.continue-hint') && !!document.querySelector('button.review-picker')"
Save-View $a 'continue-review'
Send-Prompt $otherReview '继续'
Wait-PageState $otherReview "document.querySelectorAll('.turn').length===$turns+1 && document.querySelector('.turn:last-child .prose')?.innerText.includes('Bounds.cs:1') && !!document.querySelector('.turn:last-child .review-coverage')"
Wait-PageState $a "document.querySelector('.compact-hint[role=alert]')?.innerText.includes('已有更新') && !!document.querySelector('.send:disabled')"
$null = Invoke-BrowserCommand $a Page.reload
Wait-PageState $a "document.querySelectorAll('.turn').length===$turns+1 && !!document.querySelector('.turn:last-child .continue-turn') && document.querySelector('textarea').value===''"
'PASS review continuation starts one fresh read-only turn, keeps stale drafts unsent and survives reload'
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=360;height=780;deviceScaleFactor=1;mobile=$true}
$null = Invoke-Page $a "document.querySelector('.review-mode').click()"
Wait-PageState $a "document.querySelector('.send').getBoundingClientRect().right<=innerWidth && !!document.querySelector('.review-options') && document.documentElement.scrollWidth===innerWidth"
$null = Invoke-Page $a "document.querySelector('.scroll').scrollTop=document.querySelector('.scroll').scrollHeight"
Wait-PageState $a "document.querySelector('.jump').hidden"
Save-View $a 'review-mobile'
'PASS empty review, actual Bash diff, scope selection, read-only queue recovery, reload and mobile layout'
