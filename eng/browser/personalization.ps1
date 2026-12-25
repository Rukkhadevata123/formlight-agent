# Previewing a template is local; only the expanded prompt and selected guidance are sent.
$null = Invoke-BrowserCommand $a Page.bringToFront
$null = Invoke-Page $a "document.querySelector('.shade')?.click()"
Wait-PageState $a "!document.querySelector('.panel')"
$rules = [IO.Directory]::CreateDirectory((Join-Path $root 'personalization-src'))
[IO.File]::WriteAllText((Join-Path $rules.FullName 'AGENTS.md'),'BROWSER-SCOPED-RULE')
$commands = [IO.Directory]::CreateDirectory((Join-Path $root '.agents/commands'))
[IO.File]::WriteAllText((Join-Path $commands.FullName 'explain.md'),'personalization-browser Explain $1')
$skill = [IO.Directory]::CreateDirectory((Join-Path $root '.agents/skills/browser-skill'))
[IO.File]::WriteAllText((Join-Path $skill.FullName 'SKILL.md'),"---`nname: browser-skill`ndescription: browser check`n---`nBROWSER-MANUAL-SKILL")
$null = Invoke-Page $a "document.querySelector('.new').click()"
Wait-PageState $a "!!document.querySelector('.welcome textarea')"
Select-Workspace $a $root -Recent
$null = Invoke-Page $a "document.querySelector('.manage').click()"
Wait-PageState $a "document.querySelectorAll('.role-row').length===4"
$null = Invoke-Page $a "document.querySelector('.role-row[data-role=ordinary] button.role-model').click()"
Wait-PageState $a "!!document.querySelector('.role-row[data-role=ordinary] .choice-menu.role-model:popover-open')"
$null = Invoke-Page $a "document.querySelector('.role-row[data-role=ordinary] .choice-menu.role-model:popover-open button:nth-of-type(2)').click()"
# The effort selector only appears after the application reads back the saved role.
Wait-PageState $a "!!document.querySelector('.role-row[data-role=ordinary] button.role-effort') && !document.querySelector('.role-settings [role=alert]')"
Save-View $a 'role-settings'
$null = Invoke-Page $a "document.querySelector('.shade').click()"
Wait-PageState $a "!document.querySelector('.panel')"
$null = Invoke-Page $a @'
const t=document.querySelector('textarea');t.value='/explain "personalization-src/my file.cs"';t.dispatchEvent(new Event('input',{bubbles:true}));
'@
Wait-PageState $a "!!document.querySelector('.preview-command')"
$null = Invoke-Page $a "document.querySelector('.preview-command').click()"
Wait-PageState $a "document.querySelector('.command-preview pre')?.textContent==='personalization-browser Explain personalization-src/my file.cs'"
$null = Invoke-Page $a "document.querySelector('.use-command').click()"
Wait-PageState $a "document.querySelector('textarea').value==='personalization-browser Explain personalization-src/my file.cs' && !document.querySelector('.command-preview') && !document.querySelector('.facts')"
$null = Invoke-Page $a "document.querySelector('.turn-options').click()"
Wait-PageState $a "!!document.querySelector('#turn-options-menu:popover-open')"
$null = Invoke-Page $a @'
for (const [selector,value] of [['.rule-paths','personalization-src/my file.cs'],['.manual-skills','browser-skill']]) {
    const field=document.querySelector(selector);field.value=value;field.dispatchEvent(new Event('change',{bubbles:true}));
}
'@
Wait-PageState $a "document.querySelector('.personalization').innerText.includes('role:ordinary') && document.querySelector('.turn-options')?.dataset.active==='true'"
Save-View $a 'personalization'
$null = Invoke-Page $a "document.querySelector('#turn-options-menu')?.hidePopover();document.querySelector('.send').click()"
Wait-PageState $a "!!document.querySelector('.facts') && document.body.innerText.includes('已核对个性化规则')"
'PASS role setting, local command preview, scoped rule and manual skill delivery'
