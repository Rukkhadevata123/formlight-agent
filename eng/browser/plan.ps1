# Check plan confirmation, persisted state and stale approvals in two signed-in tabs.
$null = Invoke-BrowserCommand $a Page.bringToFront
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=1440;height=960;deviceScaleFactor=1;mobile=$false}
$null = Invoke-BrowserCommand $b Emulation.setDeviceMetricsOverride @{width=1440;height=960;deviceScaleFactor=1;mobile=$false}
$null = Invoke-Page $a "document.querySelector('.new').click()"
Wait-PageState $a "!!document.querySelector('.welcome textarea')"
Select-Workspace $a $root -Recent
$null = Invoke-Page $a "document.querySelector('.plan-mode').click()"
Wait-PageState $a "document.querySelector('.plan-mode').ariaPressed==='true'"
Send-Prompt $a 'plan-browser-draft 只读调查'
Wait-PageState $a "document.querySelector('.task-plan')?.dataset.status==='Draft' && document.querySelector('.task-plan summary')?.textContent.includes('草案') && !!document.querySelector('.facts') && !!document.querySelector('.resume-plan')"
$planUrl = Invoke-Page $a 'location.href'
$null = Invoke-BrowserCommand $b Page.navigate @{url=$planUrl}
Wait-PageState $b "!!document.querySelector('.pause-plan')"
$null = Invoke-Page $a "document.querySelector('.resume-plan').click()"
Wait-PageState $a "!!document.querySelector('.plan-approval') && document.querySelector('.send').disabled"
$null = Invoke-Page $a "document.querySelector('.plan-approval').click()"
Wait-PageState $a "document.querySelector('.plan-approval').checked && !document.querySelector('.send').disabled"
$null = Invoke-Page $b "document.querySelector('.pause-plan').click()"
Wait-PageState $a "document.querySelector('.task-plan')?.dataset.status==='Paused' && document.querySelector('.task-plan summary')?.textContent.includes('已暂停') && !document.querySelector('.plan-approval').checked && document.querySelector('.send').disabled"
Save-View $a 'plan-approval'
$null = Invoke-Page $a "document.querySelector('.plan-approval').click()"
Send-Prompt $a 'plan-browser-edit 按已确认计划实施'
Wait-PageState $a "document.querySelectorAll('.facts').length===2 && document.querySelector('article:last-child .task-plan')?.innerText.includes('No test was run') && document.querySelector('article:last-child .task-plan')?.innerText.includes('0 项验证通过')"
$null = Invoke-BrowserCommand $a Page.reload
Wait-PageState $a "document.querySelector('article:last-child .task-plan')?.dataset.status==='Paused' && document.querySelector('article:last-child .task-plan summary')?.textContent.includes('已暂停') && !!document.querySelector('.clear-plan')"
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=360;height=780;deviceScaleFactor=1;mobile=$true}
Wait-PageState $a "document.querySelector('.send').getBoundingClientRect().right<=innerWidth && document.documentElement.scrollWidth<=innerWidth"
Save-View $a 'plan-mobile'
$null = Invoke-Page $a "document.querySelector('.clear-plan').click()"
Wait-PageState $a "!document.querySelector('.goal-controls') && !document.querySelector('article:last-child .task-plan')"
$null = Invoke-BrowserCommand $a Emulation.clearDeviceMetricsOverride
'PASS plan mode, two-tab approval invalidation, persisted progress, unverified evidence, narrow layout and clear'
