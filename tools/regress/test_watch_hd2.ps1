# Run with pwsh -NoProfile -File tools/regress/test_watch_hd2.ps1
# Use isolated runspaces and intercept the build at the boundary. No manager is started.
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\watch-hd2.ps1')).ProviderPath
$arguments = [Collections.Concurrent.ConcurrentQueue[string]]::new()
$release = [Threading.ManualResetEventSlim]::new($false)
$ready = [Threading.ManualResetEventSlim]::new($false)
$probe = {
    param($scriptPath, $arguments, $ready, $release, $hold)
    function dotnet {
        $arguments.Enqueue(($args -join ' '))
        if ($hold) {
            $ready.Set()
            if (-not $release.Wait(30000)) { throw 'Timed out waiting for the duplicate launch.' }
        }
        throw 'Watch build intercepted'
    }
    try { & $scriptPath Release -NoLaunch }
    catch { if ($_.Exception.Message -ne 'Watch build intercepted') { throw } }
}
function Start-WatcherProbe([bool]$hold) {
    $ps = [PowerShell]::Create()
    $null = $ps.AddScript($probe.ToString()).AddArgument($scriptPath).AddArgument($arguments).AddArgument($ready).AddArgument($release).AddArgument($hold)
    [pscustomobject]@{ Pipeline = $ps; Handle = $ps.BeginInvoke() }
}
function Complete-WatcherProbe($worker) {
    try {
        if (-not $worker.Handle.AsyncWaitHandle.WaitOne(15000)) { throw 'Watcher did not exit.' }
        $null = $worker.Pipeline.EndInvoke($worker.Handle)
        if ($worker.Pipeline.Streams.Error.Count) { throw ($worker.Pipeline.Streams.Error -join [Environment]::NewLine) }
    }
    finally { $worker.Pipeline.Dispose() }
}
$checkout = [IO.Directory]::CreateTempSubdirectory('hd2mm-watcher-')
$tools = Join-Path $checkout.FullName 'tools'
$scriptPath = Join-Path $tools 'watch-hd2.ps1'
try {
    # The lock must belong to a test checkout, even if a developer is editing the real one.
    $null = New-Item -ItemType Directory -Path $tools
    Copy-Item -LiteralPath $source -Destination $scriptPath
    $first = Start-WatcherProbe $true
    try {
        if (-not $ready.Wait(15000)) { throw 'First watcher did not reach the build.' }
        Complete-WatcherProbe (Start-WatcherProbe $false)
        $overlap = $arguments.Count
    }
    finally {
        $release.Set()
        Complete-WatcherProbe $first
    }
    Complete-WatcherProbe (Start-WatcherProbe $false)
    $launches = $arguments.ToArray()
    "Concurrent builds: $overlap. Builds after independent restart: $($launches.Count)."
    foreach ($line in $launches) { "dotnet $line" }
    if ($overlap -ne 1 -or $launches.Count -ne 2) { throw 'Only one watcher may build at a time.' }
    foreach ($line in $launches) {
        if ($line.Split(' ') -notcontains '-m:2' -or $line.Split(' ') -notcontains '--disable-build-servers') {
            throw 'A dev build could retain build servers.'
        }
    }
}
finally {
    $release.Dispose()
    $ready.Dispose()
    [IO.File]::Delete($scriptPath)
    if (Test-Path -LiteralPath $tools) { [IO.Directory]::Delete($tools) }
    $checkout.Delete()
}
