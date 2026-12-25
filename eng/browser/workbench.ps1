# Exercise source browsing, real tool receipts, full per-turn diff and two-tab recovery.
$null = Invoke-BrowserCommand $a Page.bringToFront
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=1440;height=960;deviceScaleFactor=1;mobile=$false}
$null = Invoke-BrowserCommand $b Emulation.setDeviceMetricsOverride @{width=1440;height=960;deviceScaleFactor=1;mobile=$false}
$folder = [IO.Directory]::CreateDirectory((Join-Path $root 'workbench'))
$target = Join-Path $folder.FullName 'target.txt'
$linesFile = Join-Path $folder.FullName 'lines.txt'
$longName = 'very-long-component-filename-for-ellipsis-truncation-check-example.cs'
[IO.File]::WriteAllText($target,"before`n")
[IO.File]::WriteAllText($linesFile, ((1..20 | ForEach-Object { "line-$_" }) -join "`r`n") + "`r`n")
[IO.File]::WriteAllText((Join-Path $folder.FullName $longName), "public class LongFileNameSample {}`n")
$null = Invoke-Page $a "document.querySelector('.new').click()"
Wait-PageState $a "!!document.querySelector('.welcome textarea')"
Select-Workspace $a $root -Recent
$null = Invoke-Page $a "document.querySelector('.browse-source').click()"
Wait-PageState $a "Array.from(document.querySelectorAll('.source-folder')).some(b=>b.dataset.path==='workbench' && b.querySelector('.entry-name')?.textContent.trim()==='workbench')"
Wait-PageState $a "(() => { const row = document.querySelector('.source-folder'); if (!row) return false; const r = row.getBoundingClientRect(); const icon = row.querySelector('.icon:first-child')?.getBoundingClientRect(); const name = row.querySelector('.entry-name')?.getBoundingClientRect(); const chev = row.querySelector('.icon:last-child')?.getBoundingClientRect(); return getComputedStyle(row).justifyContent !== 'center' && icon && name && chev && icon.left - r.left <= 16 && name.left >= icon.right && r.right - chev.right <= 16 && document.querySelector('.source-location .source-crumb')?.textContent.trim() === 'demo-project'; })()"
Save-View $a 'source-tree-root'
$null = Invoke-Page $a "document.querySelector('.source-folder[data-path=workbench]').focus()"
Wait-PageState $a "document.activeElement?.dataset.path==='workbench'"
$null = Invoke-Page $a "document.querySelector('.source-folder[data-path=workbench]').click()"
Wait-PageState $a "!!document.querySelector('.tree-file[data-path=`"workbench/target.txt`"]') && document.querySelector('.tree-file[data-path=`"workbench/target.txt`"] .entry-name')?.textContent.trim()==='target.txt' && !!document.querySelector('.tree-file[data-path=`"workbench/$longName`"]') && document.querySelector('.source-location')?.textContent.includes('workbench')"
$null = Invoke-Page $a "document.querySelector('.tree-file[data-path=`"workbench/target.txt`"]').click()"
Wait-PageState $a "(() => { const panel = document.querySelector('.source-panel.docked'); const list = document.querySelector('.source-pane-list')?.getBoundingClientRect(); const preview = document.querySelector('.source-pane-preview')?.getBoundingClientRect(); const wb = document.querySelector('.workbench'); const srcBtn = document.querySelector('.browse-source'); const topH = srcBtn?.getBoundingClientRect().height ?? 99; return document.querySelector('.source-lines')?.innerText.includes('before') && !document.querySelector('.source-selection') && document.querySelector('.tree-file[data-path=`"workbench/target.txt`"]')?.getAttribute('aria-current')==='true' && panel && panel.scrollWidth<=panel.clientWidth && wb && wb.scrollWidth<=wb.clientWidth && srcBtn?.getAttribute('aria-pressed')==='true' && topH<=40 && list && preview && list.right <= preview.left + 1; })()"
Save-View $a 'source-tree'
$null = Invoke-Page $a "document.querySelector('.source-attach').click()"
Wait-PageState $a "document.querySelector('.attachments')?.textContent.includes('workbench/target.txt')"
$null = Invoke-Page $a "document.querySelector('.attachments button:last-child').click()"
Wait-PageState $a "!document.querySelector('.attachments')"
# Medium laptop viewport auto-collapses the rail into a drawer while keeping split workbench readable.
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=1280;height=800;deviceScaleFactor=1;mobile=$false}
Wait-PageState $a "(() => { const wb = document.querySelector('.workbench'); const rail = document.querySelector('.rail'); const menu = document.querySelector('.show-rail.mobile'); return wb && wb.clientWidth>=560 && wb.scrollWidth<=wb.clientWidth && rail && rail.getBoundingClientRect().right<=1 && menu && getComputedStyle(menu).display!=='none'; })()"
Save-View $a 'source-tree-1280'
# Narrow viewport toggles between file preview and directory list while preserving subdirectory position.
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=360;height=780;deviceScaleFactor=1;mobile=$true}
Wait-PageState $a "document.documentElement.scrollWidth<=innerWidth && getComputedStyle(document.querySelector('.source-back')).display!=='none' && getComputedStyle(document.querySelector('.source-pane-list')).display==='none'"
Save-View $a 'source-tree-mobile'
$null = Invoke-Page $a "document.querySelector('.source-back').click()"
Wait-PageState $a "!document.querySelector('.source-lines') && !!document.querySelector('.tree-file[data-path=`"workbench/target.txt`"]')"
$null = Invoke-Page $a "document.querySelector('.source-parent').click()"
Wait-PageState $a "!!document.querySelector('.source-folder[data-path=workbench]')"
$null = Invoke-BrowserCommand $a Emulation.setDeviceMetricsOverride @{width=1440;height=960;deviceScaleFactor=1;mobile=$false}
# Line-range attach from context-padded docked preview must cite exact lines and survive send-time verification.
$null = Invoke-Page $a @'
const sq = document.querySelector('.source-path');
sq.value = 'workbench/lines.txt:10-11';
sq.dispatchEvent(new Event('input', {bubbles: true}));
'@
Wait-PageState $a "!!document.querySelector('.preview-path:enabled')"
$null = Invoke-Page $a "document.querySelector('.preview-path').click()"
Wait-PageState $a "document.querySelectorAll('.source-lines .cited').length===2 && document.querySelector('.source-lines .cited').dataset.line==='10' && document.querySelectorAll('.source-lines > span').length===10"
$null = Invoke-Page $a "document.querySelector('.source-attach').click()"
Wait-PageState $a "document.querySelector('.attachments')?.textContent.includes('workbench/lines.txt:10-11') && !document.querySelector('.attachments')?.textContent.includes('6-15')"
$null = Invoke-Page $a "document.querySelector('.source-panel header button').click()"
Wait-PageState $a "!document.querySelector('.source-panel')"
$null = Invoke-Page $a "document.querySelector('.modes button:last-child').click()"
Wait-PageState $a "document.querySelector('.modes button:last-child').ariaPressed==='true'"
Send-Prompt $a 'workbench-browser'
Wait-PageState $a "!!document.querySelector('.facts') && document.querySelector('.sent-attachments')?.textContent.includes('workbench/lines.txt:10-11') && !!document.querySelector('[data-call=diagnostic] .locate-diagnostics') && !!document.querySelector('.review-recovery')"
$null = Invoke-Page $a "document.querySelector('[data-call=diagnostic]').open=true;document.querySelector('.locate-diagnostics').click()"
Wait-PageState $a "document.querySelector('.diagnostic-source')?.innerText.includes('workbench/target.txt:1:2')"
$null = Invoke-Page $a "document.querySelector('.diagnostic-source').click()"
Wait-PageState $a "document.querySelector('.source-lines .cited')?.innerText==='after'"
Save-View $a 'diagnostic-source'
$null = Invoke-Page $a "document.querySelector('.source-panel header button').click()"
Wait-PageState $a "!document.querySelector('.source-panel')"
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
