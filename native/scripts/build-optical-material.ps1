param([Parameter(Mandatory)][string]$Source,[Parameter(Mandatory)][string]$OutputDirectory,[Parameter(Mandatory)][string]$Packages)
$ErrorActionPreference='Stop'
$sourcePath=(Resolve-Path -LiteralPath $Source).Path
$outputPath=[IO.Path]::GetFullPath($OutputDirectory)
$include=[IO.Path]::GetFullPath((Join-Path $Packages 'microsoft.windowsappsdk.winui/2.3.9/include'))
if(!(Test-Path -LiteralPath (Join-Path $include 'microsoft.ui.xaml.media.dxinterop.h'))){throw 'Locked WinUI 2.3.9 interop header missing'}
$dll=Join-Path $outputPath 'TheOrder.OpticalMaterial.dll'
$sourceTime=(Get-Item -LiteralPath $sourcePath).LastWriteTimeUtc
$header=Join-Path (Split-Path $sourcePath) 'GallerySource.h'
if(Test-Path -LiteralPath $header){$sourceTime=@($sourceTime,(Get-Item -LiteralPath $header).LastWriteTimeUtc)|Sort-Object -Descending|Select-Object -First 1}
if((Test-Path -LiteralPath $dll) -and (Get-Item -LiteralPath $dll).LastWriteTimeUtc -gt $sourceTime){return}
$options='/utf-8 /LD /I"{0}" "{1}" /Fo"{2}\OpticalRenderer.obj" /Fe"{3}" /link d3d11.lib dxgi.lib d3dcompiler.lib d2d1.lib dwrite.lib windowscodecs.lib ole32.lib /IMPLIB:"{2}\TheOrder.OpticalMaterial.lib"' -f $include,$sourcePath,$outputPath,$dll
& "$PSScriptRoot/compile-material.ps1" -OutputDirectory $outputPath -Name compile-optical -Options $options
