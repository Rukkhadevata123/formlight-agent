$a = Open-TestTab $url
Wait-PageState $a "!!document.querySelector('[name=accessCode]')"
$null = Invoke-BrowserCommand $a Page.bringToFront
Wait-PageState $a "document.readyState==='complete' && document.activeElement.matches('.gate h1')"
Save-View $a 'login'
if (!(Invoke-Page $a "getComputedStyle(document.activeElement).outlineStyle==='none'")) { throw 'Login heading shows a focus ring' }
foreach ($target in '[name=accessCode]', '.gate button') {
    $null = Invoke-BrowserCommand $a Input.dispatchKeyEvent @{type='keyDown';key='Tab';code='Tab';windowsVirtualKeyCode=9}
    $null = Invoke-BrowserCommand $a Input.dispatchKeyEvent @{type='keyUp';key='Tab';code='Tab';windowsVirtualKeyCode=9}
    Wait-PageState $a "document.activeElement.matches('$target') && getComputedStyle(document.activeElement).outlineStyle!=='none'"
}
'PASS login heading has no ring and keyboard focus stays visible on form controls'
$null = Invoke-Page $a "document.querySelector('[name=accessCode]').value='$code';document.querySelector('form').requestSubmit()"
Wait-PageState $a "!!document.querySelector('.manage')"
Wait-PageState $a "!!document.querySelector('.choose-first') && !document.querySelector('textarea')"
# The exit assertions require motion even on Windows runners that disable animations.
# Tab B separately exercises the reduced-motion layout.
$null = Invoke-BrowserCommand $a Emulation.setEmulatedMedia @{features=@(@{name='prefers-reduced-motion'; value='no-preference'})}
Wait-PageState $a "matchMedia('(prefers-reduced-motion: no-preference)').matches"
Save-View $a 'empty'
$null = Invoke-Page $a "document.querySelector('.workspace-picker').click()"
Wait-PageState $a "!!document.querySelector('.workspaces') && getComputedStyle(document.querySelector('.shade')).backdropFilter==='none'"
# A slow exit must still finish before Blazor removes the panel.
$null = Invoke-BrowserCommand $a Animation.enable
$null = Invoke-BrowserCommand $a Animation.setPlaybackRate @{playbackRate=0.4}
$null = Invoke-Page $a "window.workspacesClosed=false;document.querySelector('.workspaces').addEventListener('animationend',e=>{if(e.animationName==='panel-out')window.workspacesClosed=true});document.querySelector('.shade').click()"
Wait-PageState $a "window.workspacesClosed && !document.querySelector('.workspaces')"
$null = Invoke-BrowserCommand $a Animation.setPlaybackRate @{playbackRate=1}
$null = Invoke-BrowserCommand $a Animation.disable
$root = Join-Path $fixture.FullName 'demo-project'
$second = Join-Path $fixture.FullName 'other/demo-project'
Select-Workspace $a $root
'PASS authenticated web startup without pre-registered workspaces'
$null = Invoke-Page $a "document.querySelector('.manage').click()"
Wait-PageState $a "document.querySelector('#key')?.type==='password'"
$null = Invoke-Page $a @'
for (const [id,value] of Object.entries({'provider-id':'example',endpoint:'https://provider.invalid/api',model:'demo-model',key:'browser-fixture'})) {
   const input=document.getElementById(id);input.value=value;input.dispatchEvent(new Event('change',{bubbles:true}));
}
document.querySelector('.panel input[type=checkbox]')?.click();
document.querySelector('.panel form').requestSubmit()
'@
Wait-PageState $a "!document.querySelector('.panel') && document.querySelector('.model-picker.picker')?.dataset.choice.includes('example')"
$config = Join-Path $fixture.FullName settings.json
$providers = dotnet $cli providers --settings $config | ConvertFrom-Json
if ($providers.id -ne 'example' -or (Get-Content $config -Raw).Contains('browser-fixture')) { throw 'Secret or registry mismatch' }
Save-View $a 'welcome'
$null = Invoke-Page $a "document.querySelector('.theme').click()"
Save-View $a 'welcome-alt'
$null = Invoke-Page $a "document.querySelector('.manage').click()"
Wait-PageState $a "document.querySelectorAll('.provider-row').length === 1 && document.querySelector('#key').value === '' && getComputedStyle(document.querySelector('.shade')).backdropFilter==='none'"
Save-View $a 'providers'
$null = Invoke-Page $a "window.panelClosed=false;document.querySelector('.panel').addEventListener('animationend',e=>{if(e.animationName==='panel-out')window.panelClosed=true});true"
$null = Invoke-Page $a "document.querySelector('.panel header button').click()"
Wait-PageState $a "!document.querySelector('.panel')"
if (!(Invoke-Page $a 'window.panelClosed')) { throw 'Provider dialog was removed without an exit animation' }
'PASS login and provider shared with CLI'
