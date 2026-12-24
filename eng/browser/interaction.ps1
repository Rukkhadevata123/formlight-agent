# Exercise the durable waiting state, cross-tab resolution and continuation.
$null = Invoke-BrowserCommand $a Page.bringToFront
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=1440;height=960;deviceScaleFactor=1;mobile=$false}
$null = Invoke-BrowserCommand $b Emulation.setDeviceMetricsOverride @{width=1440;height=960;deviceScaleFactor=1;mobile=$false}
$null = Invoke-Page $a "document.querySelector('.new').click()"
Wait-PageState $a "!!document.querySelector('.welcome textarea')"
Select-Workspace $a $root -Recent
Wait-PageState $a "document.querySelector('.notice-toggle').ariaPressed==='false'"
Send-Prompt $a 'question-browser-draft'
Wait-PageState $a "!!document.querySelector('.facts') && document.querySelector('.human-question')?.innerText.includes('Choose the target') && !document.querySelector('.cancel')"
$questionUrl = Invoke-Page $a 'location.href'
$null = Invoke-BrowserCommand $b Page.navigate @{url=$questionUrl}
Wait-PageState $b "!!document.querySelector('.human-question .question-answer button')"
$null = Invoke-BrowserCommand $a Page.reload
Wait-PageState $a "!!document.querySelector('.human-question .question-answer button')"
Save-View $a 'waiting-question'
$null = Invoke-Page $b "Array.from(document.querySelectorAll('.human-question .question-answer button')).find(b=>b.textContent==='beta').click()"
foreach ($tab in $a,$b) {
    Wait-PageState $tab "document.querySelector('.question-resolution')?.innerText.includes('beta') && !document.querySelector('.human-question .question-answer')"
}
Send-Prompt $a 'question-browser-resume'
Wait-PageState $a "document.querySelectorAll('.facts').length===2 && document.querySelector('article:last-child .prose')?.innerText.includes('答复已接收')"
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=360;height=780;deviceScaleFactor=1;mobile=$true}
Wait-PageState $a "document.querySelector('.send').getBoundingClientRect().right<=innerWidth && document.documentElement.scrollWidth<=innerWidth"
$null = Invoke-BrowserCommand $a Emulation.clearDeviceMetricsOverride
'PASS blocking question survives reload, one cross-tab resolution and explicit continuation'
