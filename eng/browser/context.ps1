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
Set-PageFields $a @{compactAtPercent=72; repeatLimit=3}
Wait-PageState $a "document.querySelector('[data-setting=compactAtPercent] strong')?.textContent==='72' && document.querySelector('[data-setting=repeatLimit] strong')?.textContent==='3'"
$null = Invoke-Page $a "document.querySelector('.harness-panel .primary').click()"
Wait-PageState $a "!document.querySelector('.panel')"
$null = Invoke-Page $a "document.querySelector('.preferences').click()"
Wait-PageState $a "document.querySelector('[name=compactAtPercent]')?.value==='72'"
Set-PageFields $a @{repeatLimit=4}
Wait-PageState $a "document.querySelector('[data-setting=repeatLimit] strong')?.textContent==='4'"
$null = Invoke-Page $a "document.querySelector('.policy-tabs button:last-child').click()"
Wait-PageState $a "document.querySelector('[name=compactAtPercent]')?.placeholder==='72' && document.querySelector('[name=repeatLimit]')?.placeholder==='4'"
Set-PageFields $a @{compactAtPercent=85; toolBatchTokens=1024}
$null = Invoke-Page $a "document.querySelector('[data-field=autoCompact][data-value=开启]').click()"
$null = Invoke-Page $a "document.querySelector('[data-field=proposeMemories][data-value=关闭]').click()"
Wait-PageState $a "document.querySelector('[data-setting=priorityToolTokens] strong')?.textContent==='1024' && document.querySelector('[data-setting=compactAtPercent] strong')?.textContent==='85' && document.querySelector('[data-setting=useMemories] strong')?.textContent==='开启' && document.querySelector('[data-setting=proposeMemories] strong')?.textContent==='关闭'"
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
