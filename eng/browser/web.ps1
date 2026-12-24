# The preceding review leaves a second tab in front and this tab at mobile width.
$null = Invoke-BrowserCommand $a Page.bringToFront
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=1440;height=960;deviceScaleFactor=1;mobile=$false}
$null = Invoke-Page $a "document.querySelector('.new').click()"
Wait-PageState $a "!!document.querySelector('.welcome textarea')"
Select-Workspace $a $root -Recent
$null = Invoke-Page $a "document.querySelector('.manage').click()"
Wait-PageState $a "!!document.querySelector('#key')"
$null = Invoke-Page $a @'
for (const [id,value] of Object.entries({'provider-id':'docs',endpoint:'https://api.deepseek.com/v1',model:'lookup-model',key:'web-fixture'})) {
   const input=document.getElementById(id);input.value=value;input.dispatchEvent(new Event('change',{bubbles:true}));
}
document.querySelector('#key').closest('form').requestSubmit();
'@
Wait-PageState $a "!document.querySelector('.panel') && document.querySelector('.model-picker.picker')?.dataset.choice.includes('lookup-model')"
$null = Invoke-Page $a "document.querySelector('button.model-picker').click()"
Wait-PageState $a "!!document.querySelector('.model-picker:popover-open')"
$null = Invoke-Page $a "document.querySelector('.model-picker button[data-value*=example]').click()"
Wait-PageState $a "document.querySelector('.model-picker.picker').dataset.choice.includes('example') && !document.querySelector('.web-grant')"
$null = Invoke-Page $a "document.querySelector('.attach').click()"
Wait-PageState $a "!!document.querySelector('#attach-menu:popover-open')"
$null = Invoke-Page $a "document.querySelector('.web-options').click()"
Wait-PageState $a "!!document.querySelector('[data-web=docs]') && !document.querySelector('[data-web=example]')"
Save-View $a 'web-service'
$null = Invoke-Page $a "document.querySelector('[data-web=docs]').click()"
Wait-PageState $a "!!document.querySelector('.web-grant') && !document.querySelector('.panel')"
Send-Prompt $a 'web-lookup-check 查阅公开参考文档。'
Wait-PageState $a "!!document.querySelector('.facts') && !document.querySelector('.web-grant') && document.querySelectorAll('.web-sources a').length===1"
$null = Invoke-Page $a "document.querySelector('.web-sources summary').click();document.querySelector('.hidden-details .toggle-details')?.click()"
Wait-PageState $a "document.querySelector('.web-sources').open && document.querySelector('.inspector').offsetWidth>240"
$null = Invoke-Page $a "document.querySelector('.inspector-tab[data-tab=usage]').click()"
Wait-PageState $a "document.querySelector('.web-usage')?.innerText.includes('0.01') && document.querySelector('.web-sources a')?.href==='https://docs.example.org/source' && document.querySelector('.web-sources').innerText.includes('已读正文')"
Save-View $a 'web-sources'
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=360;height=780;deviceScaleFactor=1;mobile=$true}
Wait-PageState $a "document.documentElement.scrollWidth<=innerWidth"
'PASS one-turn web lookup, separate credentials, public sources and independent billing'
