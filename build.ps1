param([switch]$Smoke)

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$wpf = Join-Path $framework 'WPF'
$bin = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Path $bin -Force | Out-Null

$compile = @(
    '/nologo', '/platform:x64', '/optimize+', '/codepage:65001', '/utf8output', '/warnaserror+',
    "/reference:$framework\System.Management.dll", "/reference:$framework\System.Xml.Linq.dll", "/reference:$framework\System.Xaml.dll", "/reference:$wpf\WindowsBase.dll",
    "/reference:$wpf\PresentationCore.dll", "/reference:$wpf\PresentationFramework.dll",
    "/win32manifest:$PSScriptRoot\app.manifest", "/win32icon:$PSScriptRoot\DualRoute.ico"
)
foreach ($resource in 'Theme.xaml','MainWindow.xaml','ProgramPicker.xaml','RuleDetails.xaml','PolicyHelp.xaml','Trial.xaml') {
    $compile += "/resource:$PSScriptRoot\$resource,$resource"
}
$sources = (Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs').FullName

if ($Smoke) {
    $checks = (Get-ChildItem -LiteralPath "$PSScriptRoot\checks" -Filter '*.cs').FullName
    & $compiler /target:exe /main:DualRoute.Smoke "/out:$bin\DualRoute.Smoke.exe" @compile @sources @checks
} else {
    & $compiler /target:winexe /main:DualRoute.Launcher "/out:$bin\DualRoute.exe" @compile @sources
}
if ($LASTEXITCODE -ne 0) { throw "Compiler exited with code $LASTEXITCODE" }
