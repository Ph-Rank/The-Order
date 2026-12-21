param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('compile', 'compile-optical')][string]$Name = 'compile',
    [Parameter(Mandatory)][string]$Options
)
$ErrorActionPreference='Stop'
$vswhere=Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles(x86)')) 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs=& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if(!$vs){throw 'Installed x64 C++ Build Tools required'}
$vcvars=Join-Path $vs 'VC/Auxiliary/Build/vcvars64.bat'

[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
$batch=Join-Path $OutputDirectory "$Name.cmd"

# A long inherited PATH can make cmd lose findstr and vcvars skip the Windows SDK.
# Give only this child the system tools. vcvars supplies the selected compiler.
$lines=@(
    '@echo off'
    'set "PATH=%SystemRoot%\System32;%SystemRoot%;%SystemRoot%\System32\Wbem;%SystemRoot%\System32\WindowsPowerShell\v1.0"'
    ('call "{0}" >nul' -f $vcvars)
    'if errorlevel 1 exit /b %errorlevel%'
    'cl /nologo /std:c++17 /EHsc /MD /O2 /W4 /WX @"%~dpn0.rsp"'
    'exit /b %errorlevel%'
)
# Keep paths and flags out of the command interpreter, including non-ASCII names.
[IO.File]::WriteAllText([IO.Path]::ChangeExtension($Batch,'rsp'),$Options,[Text.Encoding]::Unicode)
[IO.File]::WriteAllLines($Batch,$lines,[Text.Encoding]::Default)
Push-Location -LiteralPath $OutputDirectory
try { & "$env:SystemRoot\System32\cmd.exe" /d /c "$Name.cmd" }
finally { Pop-Location }
if($LASTEXITCODE){throw "Native material compilation failed ($LASTEXITCODE)"}
