#requires -Version 7.3
[CmdletBinding(DefaultParameterSetName='Build')]
param(
    [Parameter(ParameterSetName='Build')][string]$OutputDirectory = 'artifacts/package',
    [Parameter(ParameterSetName='Check', Mandatory)][string]$CheckDirectory
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content -LiteralPath "$root/Directory.Build.props" -Raw)).Project.PropertyGroup.VersionPrefix
$rid = if ($IsWindows) { 'win-x64' } elseif ($IsLinux) { 'linux-x64' } else { throw 'Expected Windows or Linux.' }
if ($env:GITHUB_REF_TYPE -eq 'tag' -and $env:GITHUB_REF_NAME -ne "v$version") { throw "Expected tag v$version." }

function New-AgentPackage([string]$OutputRoot) {
    $stage = Join-Path $OutputRoot 'stage'
    $app = Join-Path $stage 'app'
    $null = New-Item -Path $app -ItemType Directory
    foreach ($hostName in 'Web','Cli') {
        $source = Join-Path $OutputRoot $hostName
        dotnet publish "$root/src/Formlight.Agent.$hostName" -c Release -r $rid --self-contained true `
            --artifacts-path "$OutputRoot/build" -o $source -v:q -warnaserror | Out-Host
        # Share the runtime only if both publishes agree on every common file.
        foreach ($file in Get-ChildItem -LiteralPath $source -Force -File -Recurse) {
            $path = [IO.Path]::GetRelativePath($source, $file.FullName)
            $dest = Join-Path $app $path
            if (Test-Path -LiteralPath $dest) {
                if ((Get-FileHash -LiteralPath $dest).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
                    throw "Conflicting published file $path"
                }
                continue
            }
            $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest))
            [IO.File]::Copy($file.FullName, $dest)
        }
    }
    Copy-Item -LiteralPath "$root/LICENSE" -Destination $stage
    Copy-Item -LiteralPath "$root/../formlight-execution/LICENSE" -Destination "$stage/Formlight.Execution.LICENSE"
    $prefix = "$OutputRoot/formlight-agent-$rid-self-contained"
    $unpacked = Join-Path $OutputRoot 'unpacked'
    if ($IsWindows) {
        [IO.Compression.ZipFile]::CreateFromDirectory($stage, "$prefix.zip")
        [IO.Compression.ZipFile]::ExtractToDirectory("$prefix.zip", $unpacked)
    } else {
        tar -czf "$prefix.tar.gz" -C $stage app LICENSE Formlight.Execution.LICENSE
        $null = New-Item -ItemType Directory -Path $unpacked
        tar -xzf "$prefix.tar.gz" -C $unpacked
    }
    return $unpacked
}

if (!$CheckDirectory) {
    $outputRoot = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
    if (Test-Path -LiteralPath $outputRoot) { throw "Choose a new package directory. Already exists: $outputRoot" }
    $CheckDirectory = New-AgentPackage $outputRoot
}
$package = (Resolve-Path -LiteralPath $CheckDirectory).Path
$runtime = if ($IsWindows) { 'coreclr.dll' } else { 'libcoreclr.so' }
foreach ($path in 'LICENSE','Formlight.Execution.LICENSE',"app/$runtime",'app/wwwroot/vendor/highlight-LICENSE.txt') {
    if (!(Test-Path -LiteralPath "$package/$path" -PathType Leaf)) { throw "Missing $path" }
}
foreach ($hostName in 'Web','Cli') {
    $identity = [Reflection.AssemblyName]::GetAssemblyName("$package/app/Formlight.Agent.$hostName.dll")
    if ($identity.Version.ToString(3) -ne $version) { throw "Expected $hostName $version." }
}
$extension = if ($IsWindows) { '.exe' } else { '' }
& "$package/app/Formlight.Agent.Cli$extension" --replay MixedBatch

# Exercise the extracted host with a fresh profile and no existing workspace or API key.
. "$PSScriptRoot/browser/driver.ps1"
$fixture = [IO.Directory]::CreateTempSubdirectory('formlight-package-')
$web = $null
try {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    $listener.Stop()
    $url = "http://127.0.0.1:$port/"
    $web = Start-TestProcess "$package/app/Formlight.Agent.Web$extension" @('--settings','settings.json','--port',"$port") -CaptureOutput
    $errors = $web.StandardError.ReadToEndAsync()
    do {
        $line = $web.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(15)).GetAwaiter().GetResult()
        if ($null -eq $line) { throw "Package host exited. $($errors.Result)" }
    } until ($line -match '^Access code: ([A-F0-9]{32})$')
    $code = $Matches[1]
    $logs = $web.StandardOutput.ReadToEndAsync()
    & "$PSScriptRoot/browser/http.ps1" $url $port
    $session = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
    $login = Invoke-WebRequest "${url}login" -WebSession $session -TimeoutSec 10
    $csrf = ($login.InputFields | Where-Object name -eq '__RequestVerificationToken').value
    if (!$csrf) { throw 'Missing antiforgery token.' }
    $page = Invoke-WebRequest "${url}login" -WebSession $session -TimeoutSec 10 -Method Post `
        -Body @{accessCode=$code; __RequestVerificationToken=$csrf}
    if ($page.BaseResponse.RequestMessage.RequestUri.AbsolutePath -ne '/' -or !$page.Content.Contains('Blazor:')) {
        throw 'Package login failed.'
    }
    $assets = [regex]::Matches($page.Content, '(?:href|src)="([^"]+\.(?:css|js|svg))"')
    if ($assets.Count -lt 5) { throw 'Missing static assets.' }
    foreach ($match in $assets) {
        $path = $match.Groups[1].Value.TrimStart('/')
        if ($path.Contains(':')) { throw 'Unexpected asset URL.' }
        $response = Invoke-WebRequest "$url$path" -WebSession $session -TimeoutSec 10
        if ($response.StatusCode -ne 200 -or $response.RawContentLength -lt 10) { throw "Missing $path." }
    }
    "PASS $rid $version login and $($assets.Count) static assets"
} finally {
    if ($web) {
        if (!$web.HasExited) { $web.Kill($true); $web.WaitForExit() }
        $web.Dispose()
    }
    if ($fixture.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())) {
        $fixture.Delete($true)
    }
}
