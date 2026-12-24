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
Wait-PageState $a "document.querySelectorAll('.tool-group .tool').length===2 && !!document.querySelector('.facts') && !!document.querySelector('.inspector-tab[data-tab=changes] small')"
Wait-PageState $a "document.querySelector('[data-call=verify][open]')?.innerText.includes('exit 17') && document.querySelector('.output pre.danger')?.textContent.includes('check wording')"
Wait-PageState $a "document.querySelector('[data-call=verify] strong')?.textContent.includes('验证') && document.querySelector('.facts')?.innerText.includes('验证通过 0/1') && document.querySelector('.facts .danger')?.textContent.includes('失败 1')"
Wait-PageState $a "document.querySelector('.context-info progress')?.max===272000"
$null = Invoke-Page $a "document.querySelector('.inspector-tab[data-tab=usage]').click()"
Wait-PageState $a "document.querySelector('.usage')?.innerText.includes('115')"
$null = Invoke-Page $a "document.querySelector('.inspector-tab[data-tab=changes]').click()"
Wait-PageState $a "document.querySelectorAll('.writes .file-row').length===1 && document.querySelector('.writes .patch-count').textContent==='+1−1'"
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
Wait-PageState $a "!!document.querySelector('[data-call=commit][open] .diff .added') && !!document.querySelector('[data-call=commit] .diff .removed') && !document.querySelector('[data-call=preview]').open && !!document.querySelector('[data-call=commit] .patch-source-jump')"
Save-View $a 'diff'
$null = Invoke-Page $a "document.querySelector('[data-call=commit] .patch-source-jump').click()"
Wait-PageState $a "!!document.querySelector('.source-panel.docked') && document.querySelector('.source-lines')?.innerText.includes('Start at Program.cs.')"
$null = Invoke-Page $a "document.querySelector('.source-panel header button').click()"
Wait-PageState $a "!document.querySelector('.source-panel')"
$null = Invoke-BrowserCommand $b Page.navigate @{url=(Invoke-Page $a 'location.href')}
$null = Invoke-BrowserCommand $b Page.bringToFront
Wait-PageState $b "!!document.querySelector('.inspector-tab[data-tab=changes] small')"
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
