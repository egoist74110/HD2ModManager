#requires -Version 7.0
param([Parameter(Mandatory)][string]$Client)
$ErrorActionPreference = 'Stop'
$exe = Join-Path $Client 'app/HD2综合护甲系统.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    $exe = Join-Path $Client 'HD2综合护甲系统.exe'
}
$version = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
$processes = Get-CimInstance Win32_Process -Filter "Name='dotnet.exe' OR Name='testhost.exe' OR Name='VBCSCompiler.exe' OR Name='MSBuild.exe' OR Name='HD2IasWorker.exe'" |
    Select-Object ProcessId, CreationDate, CommandLine
[ordered]@{ version = $version.Split('+')[0]; productVersion = $version; processes = @($processes) } | ConvertTo-Json -Depth 4
