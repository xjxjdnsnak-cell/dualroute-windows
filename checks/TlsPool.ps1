#requires -Version 7.5
# Run in a fresh pwsh process. The portable .NET Framework build never sees
# the private test trust store or the generated key.
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'This test requires Windows and local NTFS.' }
$root = Split-Path -Parent $PSScriptRoot
$files = 'AdaptiveQuality.cs','ServiceQuality.cs','TransferEngine.cs','TransferJob.cs',
    'DirectPool.cs','FileResponse.cs','AdapterSnapshot.cs','NetworkWindow.cs','ObservationContext.cs','checks/tls/PrivateTls.cs'
$sources = foreach ($file in $files) { Join-Path $root $file }
Add-Type -Path $sources -CompilerOptions '/nowarn:0649'
$folder = [IO.Directory]::CreateDirectory((Join-Path $root 'bin/checks')).FullName
[DualRoute.PrivateTls]::Run($folder) | Tee-Object -FilePath (Join-Path $folder 'tls.txt')
