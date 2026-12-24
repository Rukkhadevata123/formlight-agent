# Exercise source browsing, real tool receipts, full per-turn diff and two-tab recovery.
$null = Invoke-BrowserCommand $a Page.bringToFront
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=1440;height=960;deviceScaleFactor=1;mobile=$false}
$null = Invoke-BrowserCommand $b Emulation.setDeviceMetricsOverride @{width=1440;height=960;deviceScaleFactor=1;mobile=$false}
$folder = [IO.Directory]::CreateDirectory((Join-Path $root 'workbench'))
$target = Join-Path $folder.FullName 'target.txt'
[IO.File]::WriteAllText($target,"before`n")
$null = Invoke-Page $a "document.querySelector('.new').click()"
Wait-PageState $a "!!document.querySelector('.welcome textarea')"
Select-Workspace $a $root -Recent
$null = Invoke-Page $a "document.querySelector('.browse-source').click()"
Wait-PageState $a "Array.from(document.querySelectorAll('.source-folder')).some(b=>b.textContent.trim()==='workbench')"
$null = Invoke-Page $a "Array.from(document.querySelectorAll('.source-folder')).find(b=>b.textContent.trim()==='workbench').click()"
Wait-PageState $a "document.querySelector('.tree-file')?.innerText.includes('workbench/target.txt')"
$null = Invoke-Page $a "document.querySelector('.tree-file').click()"
Wait-PageState $a "document.querySelector('.source-lines')?.innerText.includes('before') && !document.querySelector('.source-selection')"
Save-View $a 'source-tree'
$null = Invoke-Page $a "document.querySelector('.source-panel header button').click()"
Wait-PageState $a "!document.querySelector('.panel')"
$null = Invoke-Page $a "document.querySelector('.modes button:last-child').click()"
Wait-PageState $a "document.querySelector('.modes button:last-child').ariaPressed==='true'"
Send-Prompt $a 'workbench-browser'
Wait-PageState $a "!!document.querySelector('.facts') && !!document.querySelector('[data-call=diagnostic] .locate-diagnostics') && !!document.querySelector('.review-recovery')"
$null = Invoke-Page $a "document.querySelector('[data-call=diagnostic]').open=true;document.querySelector('.locate-diagnostics').click()"
Wait-PageState $a "document.querySelector('.diagnostic-source')?.innerText.includes('workbench/target.txt:1:2')"
$null = Invoke-Page $a "document.querySelector('.diagnostic-source').click()"
Wait-PageState $a "document.querySelector('.source-lines .cited')?.innerText==='after'"
Save-View $a 'diagnostic-source'
$null = Invoke-Page $a "document.querySelector('.source-panel header button').click()"
Wait-PageState $a "!document.querySelector('.panel')"
$null = Invoke-Page $a "document.querySelector('.request-link').click()"
Wait-PageState $a "!!document.querySelector('.turn-patch')"
$null = Invoke-Page $a "document.querySelector('.turn-patch summary').click()"
Wait-PageState $a "document.querySelector('.turn-patch .diff')?.textContent.includes('after')"
$null = Invoke-Page $a "document.querySelector('.request-panel header button').click()"
Wait-PageState $a "!document.querySelector('.panel')"
$null = Invoke-BrowserCommand $b Page.navigate @{url=(Invoke-Page $a 'location.href')}
Wait-PageState $b "!!document.querySelector('.review-recovery')"
foreach ($tab in $a,$b) {
    $null = Invoke-Page $tab "document.querySelector('[data-call=commit]').open=true;document.querySelector('.review-recovery').click()"
    Wait-PageState $tab "!!document.querySelector('.recovery-diff') && document.querySelector('.confirm-recovery').disabled"
}
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=360;height=780;deviceScaleFactor=1;mobile=$true}
Wait-PageState $a "document.documentElement.scrollWidth<=innerWidth && document.querySelector('.recovery-panel').getBoundingClientRect().right<=innerWidth+1"
Save-View $a 'recovery-mobile'
$null = Invoke-BrowserCommand $a Emulation.clearDeviceMetricsOverride
$null = Invoke-Page $a "document.querySelector('.recovery-panel input[type=checkbox]').click()"
Wait-PageState $a "!!document.querySelector('.confirm-recovery:enabled')"
$null = Invoke-Page $a "document.querySelector('.confirm-recovery').click()"
Wait-PageState $a "document.querySelector('.recovery-panel .success')?.innerText.includes('新变更')"
if ((Get-Content -Raw -LiteralPath $target) -ne "before`n") { throw 'Restore did not reproduce original bytes' }
$null = Invoke-Page $b "document.querySelector('.recovery-panel input[type=checkbox]').click()"
Wait-PageState $b "!!document.querySelector('.confirm-recovery:enabled')"
$null = Invoke-Page $b "document.querySelector('.confirm-recovery').click()"
Wait-PageState $b "!!document.querySelector('.recovery-panel [role=alert]') && !document.querySelector('.confirm-recovery')"
if ((Get-Content -Raw -LiteralPath $target) -ne "before`n") { throw 'Stale confirmation modified the restored file' }
'PASS source tree, compiler location, full turn patch and single successful recovery across tabs'
