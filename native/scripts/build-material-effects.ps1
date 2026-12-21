param([Parameter(Mandatory)][string]$Source,[Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
$sourcePath=(Resolve-Path -LiteralPath $Source).Path
$outputPath=[IO.Path]::GetFullPath($OutputDirectory)
$dll=Join-Path $outputPath 'TheOrder.MaterialEffects.dll'
if((Test-Path -LiteralPath $dll) -and (Get-Item -LiteralPath $dll).LastWriteTimeUtc -gt (Get-Item -LiteralPath $sourcePath).LastWriteTimeUtc){return}
$options='/LD "{0}" /Fo"{1}\ChannelEffects.obj" /Fe"{2}" /link runtimeobject.lib dxguid.lib /IMPLIB:"{1}\TheOrder.MaterialEffects.lib"' -f $sourcePath,$outputPath,$dll
& "$PSScriptRoot/compile-material.ps1" -OutputDirectory $outputPath -Options $options
