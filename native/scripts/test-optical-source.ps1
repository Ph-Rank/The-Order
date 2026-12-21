param([Parameter(Mandatory)][string]$OutputDirectory,[Parameter(Mandatory)][string]$Packages,[switch]$CompileOnly)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$output=[IO.Path]::GetFullPath($OutputDirectory)
if(!$output.StartsWith($repo+'\.artifacts\',[StringComparison]::OrdinalIgnoreCase)){throw 'Isolated workspace artifact output required'}
$include=[IO.Path]::GetFullPath((Join-Path $Packages 'microsoft.windowsappsdk.winui/2.3.9/include'))
if(!(Test-Path -LiteralPath (Join-Path $include 'microsoft.ui.xaml.media.dxinterop.h'))){throw 'Locked WinUI header required'}
$source=Join-Path $repo 'native/fixtures/optical-source-regression.cpp'
$options='/utf-8 /I"{0}" "{1}" /Fo"{2}/test.obj" /Fe"{2}/test.exe" /link d3d11.lib dxgi.lib d3dcompiler.lib d2d1.lib dwrite.lib windowscodecs.lib ole32.lib' -f $include,$source,$output
& "$PSScriptRoot/compile-material.ps1" -OutputDirectory $output -Options $options
if(!$CompileOnly){& (Join-Path $output 'test.exe') Test;if($LASTEXITCODE -ne 0){throw 'Optical source regression failed'}}
