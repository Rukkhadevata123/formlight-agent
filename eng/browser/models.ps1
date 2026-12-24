$null = Invoke-BrowserCommand $a Page.bringToFront
Select-Workspace $a $second -Recent
Wait-PageState $a "document.querySelector('textarea').value==='另一个目录的草稿'"
$null = Invoke-Page $a "document.querySelector('.manage').click()"
Wait-PageState $a "!!document.querySelector('.manage-models') && getComputedStyle(document.querySelector('.shade')).backdropFilter==='none'"
$null = Invoke-Page $a "document.querySelector('.test-connection').click()"
Wait-PageState $a "!!document.querySelector('.probe-panel') && document.querySelector('.probe-plan').innerText.includes('https://provider.invalid/api') && document.querySelector('.probe-plan').innerText.includes('2 次模型请求') && !document.querySelector('.probe-result')"
$null = Invoke-Page $a "document.querySelector('.run-probe').click()"
Wait-PageState $a "document.querySelectorAll('.probe-stage[data-state=confirmed]').length===4 && document.querySelector('.probe-meta').innerText.includes('2 / 2')"
Save-View $a 'probe'
$null = Invoke-Page $a "document.querySelector('.probe-panel footer button').click()"
Wait-PageState $a "!document.querySelector('.probe-panel')"
$null = Invoke-Page $a @'
for (const [id,value] of Object.entries({'provider-id':'local-test',endpoint:'http://127.0.0.1:11434/v1',model:'local-demo'})) {
   const input=document.getElementById(id);input.value=value;input.dispatchEvent(new Event('input',{bubbles:true}));input.dispatchEvent(new Event('change',{bubbles:true}));
}
'@
Wait-PageState $a "!!document.querySelector('#local-placeholder')"
$null = Invoke-Page $a "document.querySelector('#local-placeholder').click()"
Wait-PageState $a "document.querySelector('#key').disabled"
$null = Invoke-Page $a "document.querySelector('.panel input[type=checkbox]:not(#local-placeholder)')?.click();document.querySelector('.panel > form').requestSubmit()"
Wait-PageState $a "!document.querySelector('.panel')"
$localCheck = dotnet $cli providers --settings $config | ConvertFrom-Json | ForEach-Object { $_ } | Where-Object { $_.id -eq 'local-test' }
if (!$localCheck -or $localCheck.address -ne 'http://127.0.0.1:11434/v1' -or $localCheck.label -ne 'local-test · local-demo · http://127.0.0.1:11434/v1') {
    throw 'Loopback HTTP provider or label mismatch'
}
$null = Invoke-Page $a "document.querySelector('.manage').click()"
Wait-PageState $a "document.querySelectorAll('.provider-row').length===2 && document.querySelector('.panel').innerText.includes('本机回环')"
$null = Invoke-Page $a "[...document.querySelectorAll('.provider-row')].find(r=>r.innerText.includes('local-test')).querySelector('.danger').click()"
Wait-PageState $a "[...document.querySelectorAll('.provider-row')].find(r=>r.innerText.includes('local-test')).querySelector('.danger').innerText.includes('确认')"
$null = Invoke-Page $a "[...document.querySelectorAll('.provider-row')].find(r=>r.innerText.includes('local-test')).querySelector('.danger').click()"
Wait-PageState $a "document.querySelectorAll('.provider-row').length===1"
'PASS opt-in connectivity probe and loopback HTTP provider with placeholder key'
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
$null = Invoke-Page $a "document.querySelector('.capabilities').open=true;document.querySelector('.window-editor button:nth-child(3)').click()"
Set-PageFields $a @{currency='USD'; 'input-rate'=2; 'output-rate'=10; 'read-rate'=1}
Set-PageFields $a @{efforts='none,low,high'} input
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
Set-PageFields $a @{'preset-name'='审查'; 'preset-requests'=48; 'preset-reserve'=64000}
$null = Invoke-Page $a "document.querySelector('.model-presets form').requestSubmit()"
Wait-PageState $a "document.querySelector('.model-presets summary').innerText.includes('1')"
$named = dotnet $cli providers --settings $config | ConvertFrom-Json | ForEach-Object { $_ } | Where-Object { $_.preset -eq '审查' }
if ($named.maxInputTokens -ne 984576 -or $named.maxRequests -ne 48) { throw 'Preset did not inherit the model window' }
$null = Invoke-Page $a "document.querySelector('.model-presets .model-list button').click();document.querySelector('.model-presets').scrollIntoView({block:'center',behavior:'instant'})"
Wait-PageState $a "document.querySelector('[name=preset-name]').disabled && document.querySelector('[name=preset-requests]').value==='48' && document.querySelector('.model-presets .window-editor small').textContent.replace(/[^0-9]/g,'').startsWith('98457664000')"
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
$null = Invoke-Page $a "document.querySelector('.effort button[data-value=none]').click()"
Wait-PageState $a "document.querySelector('button.effort').dataset.choice==='none'"
$null = Invoke-Page $a "document.querySelector('.manage').click()"
Wait-PageState $a "!!document.querySelector('.manage-models')"
$null = Invoke-Page $a "document.querySelector('.manage-models').click()"
Wait-PageState $a "!!document.querySelector('.new-model')"
$null = Invoke-Page $a "[...document.querySelectorAll('.model-editor > .model-list:not(.directory-results) button')].find(b=>b.innerText.trim()==='alternate').click()"
Wait-PageState $a "document.querySelector('[name=model-id]').value==='alternate'"
Set-PageFields $a @{efforts='low,high'} input
$null = Invoke-Page $a "document.querySelector('.model-editor form').requestSubmit()"
Wait-PageState $a "document.querySelector('.composer [role=alert]')?.textContent.includes('none') && document.querySelector('.send').disabled"
$null = Invoke-Page $a "document.querySelector('.panel header button').click()"
Wait-PageState $a "!document.querySelector('.panel') && document.querySelector('button.effort').dataset.choice==='none'"
$null = Invoke-Page $a "document.querySelector('button.effort').click()"
Wait-PageState $a "!!document.querySelector('.effort:popover-open')"
$null = Invoke-Page $a "document.querySelector('.effort button[data-value=high]').click()"
Wait-PageState $a "document.querySelector('button.effort').dataset.choice==='high' && !document.querySelector('.composer [role=alert]') && !!document.querySelector('.send:enabled')"
'PASS removing a selected effort blocks submission until the user chooses another level'
Wait-PageState $a "Array.from(document.querySelectorAll('.toolbar .picker')).every(p=>p.querySelector('.icon:last-child').getBoundingClientRect().left - p.querySelector('.choice-title').getBoundingClientRect().right <= 8)"
Wait-PageState $a "document.querySelector('.record-turn').getAttribute('aria-pressed')==='false'"
$null = Invoke-Page $a "document.querySelector('.turn-options').click()"
Wait-PageState $a "!!document.querySelector('#turn-options-menu:popover-open')"
$null = Invoke-Page $a "document.querySelector('.record-turn').click()"
Wait-PageState $a "!!document.querySelector('.capture-notice') && document.querySelector('.turn-options')?.dataset.active==='true'"
$null = Invoke-Page $a "document.querySelector('#turn-options-menu')?.hidePopover()"
Send-Prompt $a 'model-check 核实当前项目的入口'
Wait-PageState $a "document.querySelector('.prose')?.innerText.includes('Received alternate / high') && document.querySelector('.turn-effort')?.innerText==='high'"
$null = Invoke-Page $a "document.querySelector('.inspector-tab[data-tab=usage]').click()"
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
$null = Invoke-Page $a "document.querySelector('article:last-child .request-link').click()"
Wait-PageState $a "[...document.querySelectorAll('.request-panel .omission')].some(el=>el.innerText.includes('历史上下文') && el.innerText.includes('token') && el.innerText.includes('第 1 轮') && el.innerText.includes('工具回执'))"
Save-View $a 'history'
$null = Invoke-Page $a "document.querySelector('.request-panel header button').click()"
Wait-PageState $a "!document.querySelector('.request-panel')"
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
Wait-PageState $b "!!document.querySelector('.request-panel') && getComputedStyle(document.querySelector('.shade')).backdropFilter==='none' && document.documentElement.scrollWidth<=innerWidth"
Save-View $b 'diagnostics-mobile'
$null = Invoke-Page $b "document.querySelector('.shade').click()"
Wait-PageState $b "!document.querySelector('.panel')"
$null = Invoke-Page $b "document.querySelector('.show-rail.mobile').click()"
Wait-PageState $b "!!document.querySelector('.expanded .manage')"
$null = Invoke-Page $b "document.querySelector('.manage').click()"
Wait-PageState $b "!!document.querySelector('.test-connection') && getComputedStyle(document.querySelector('.shade')).backdropFilter==='none' && document.querySelector('.panel').scrollWidth<=document.querySelector('.panel').clientWidth && document.documentElement.scrollWidth<=innerWidth"
$null = Invoke-Page $b "document.querySelector('.test-connection').click()"
Wait-PageState $b "!!document.querySelector('.probe-panel') && document.querySelector('.panel').scrollWidth<=document.querySelector('.panel').clientWidth && document.documentElement.scrollWidth<=innerWidth"
Save-View $b 'providers-mobile'
$null = Invoke-Page $b "document.querySelector('.shade').click()"
Wait-PageState $b "!document.querySelector('.panel')"
$null = Invoke-Page $b "document.querySelector('.workspace-picker').click()"
Wait-PageState $b "!!document.querySelector('.workspaces') && getComputedStyle(document.querySelector('.shade')).backdropFilter==='none' && document.querySelector('.workspaces').scrollWidth<=document.querySelector('.workspaces').clientWidth && document.documentElement.scrollWidth<=innerWidth"
Save-View $b 'workspaces-mobile'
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
