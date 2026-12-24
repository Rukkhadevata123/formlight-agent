param([string]$Url, [int]$Port)

$rejected = Invoke-WebRequest -TimeoutSec 10 $url -Headers @{Origin='https://foreign.invalid'} -SkipHttpErrorCheck
if ($rejected.StatusCode -ne 403) { throw 'Foreign origin accepted' }
# A browser can retain cookies after a restart on the same port, or use several hosts at once.
$session = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
$csrf = "Formlight.Agent.Csrf.$port"
$other = "Formlight.Agent.Csrf.$($port - 1).other"
foreach ($name in $csrf, "$csrf.retired", $other) {
    $session.Cookies.Add([uri]$url, [Net.Cookie]::new($name, 'stale', '/'))
}
$null = Invoke-WebRequest -TimeoutSec 10 "${url}login" -WebSession $session
$cookies = $session.Cookies.GetCookies($url)
$current = @($cookies | Where-Object { $_.Name.StartsWith("$csrf.") })
if ($current.Count -ne 1 -or $current[0].Value -eq 'stale' -or $cookies[$csrf] -or !$cookies[$other]) {
    throw 'Retired CSRF cookies were reused or another port was affected.'
}
$invalid = Invoke-WebRequest -TimeoutSec 10 "${url}login" -WebSession $session -Method Post -Body @{accessCode='invalid'} -SkipHttpErrorCheck
if ($invalid.StatusCode -ne 400) { throw 'Missing antiforgery token was accepted.' }
$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$client = [Net.Http.HttpClient]::new($handler)
try {
    $unauthExport = $client.GetAsync("${url}export/$([guid]::NewGuid())?format=markdown").GetAwaiter().GetResult()
    if ([int]$unauthExport.StatusCode -ne 302 -or "$($unauthExport.Headers.Location)" -notmatch '/login') {
        throw "Unauthenticated export was not redirected to login (got $([int]$unauthExport.StatusCode))."
    }
} finally {
    $client.Dispose()
    $handler.Dispose()
}
'PASS foreign origin rejection, fresh antiforgery cookie, port-scoped cleanup, missing token and unauthenticated export rejection'
