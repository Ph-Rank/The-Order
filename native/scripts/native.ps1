param(
  [ValidateSet('Restore','Build','Test','Publish','Run')][string]$Action = 'Build',
  [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
  [string]$DotnetPath,
  [string]$DataDirectory,
  [ValidateSet('Development','Test','Production')][string]$ProfileKind = 'Test',
  [switch]$FixtureProfile,
  [switch]$AllowProductionProfile,
  [switch]$InstallSdk,
  [switch]$Published,
  [string]$PublishedPath,
  [ValidatePattern('^[A-Za-z_][A-Za-z0-9_]*$')][string[]]$TestClass,
  [string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$taskNative = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$taskRepository = Split-Path $taskNative -Parent
$taskArtifacts = Join-Path $taskRepository '.artifacts/native-phase1'
$taskSdkDirectory = Join-Path $taskArtifacts 'tools/dotnet'
$taskSdkVersion = (Get-Content -LiteralPath (Join-Path $taskNative 'global.json') -Raw | ConvertFrom-Json).sdk.version
if ($PSBoundParameters.ContainsKey('TestClass') -and ($Action -ne 'Test' -or !$TestClass -or $TestClass -contains 'SafeStorageExperimentTests')) {
  throw 'Select a native product test class for -Action Test. SafeStorageExperimentTests is a historical Electron experiment.'
}
if ($OutputDirectory -and $Action -notin 'Test','Publish') { throw '-OutputDirectory applies to Test and Publish.' }
if ($Action -in 'Test','Publish') {
  if (!$OutputDirectory) { $OutputDirectory = Join-Path $taskRepository ('.artifacts/native-' + $Action.ToLowerInvariant() + '/' + [guid]::NewGuid().ToString('N')) }
  $OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
  if (Test-Path -LiteralPath $OutputDirectory) { throw "Choose a fresh output directory. Already exists: $OutputDirectory" }
}
if ($InstallSdk -and $Action -ne 'Run') {
  # Official archive, exact version and SHA-512 from Microsoft's release manifest.
  # No registry, global PATH, workload, administrator or system installer changes.
  $taskMetadata = Invoke-RestMethod 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json'
  $taskSdk = $taskMetadata.releases | ForEach-Object { $_.sdks } | Where-Object version -eq $taskSdkVersion | Select-Object -First 1
  $taskFile = $taskSdk.files | Where-Object { $_.rid -eq 'win-x64' -and $_.name -like '*.zip' } | Select-Object -First 1
  if (-not $taskFile -or -not $taskFile.url.StartsWith('https://builds.dotnet.microsoft.com/dotnet/')) { throw 'Official pinned SDK archive not found.' }
  New-Item -ItemType Directory -Force (Join-Path $taskArtifacts 'tools') | Out-Null
  $taskArchive = Join-Path $taskArtifacts 'tools/dotnet-sdk.zip'
  Invoke-WebRequest $taskFile.url -OutFile $taskArchive
  if ((Get-FileHash -LiteralPath $taskArchive -Algorithm SHA512).Hash -ne $taskFile.hash) { throw 'SDK checksum mismatch.' }
  Expand-Archive -LiteralPath $taskArchive -DestinationPath $taskSdkDirectory -Force
}
if ($Action -ne 'Run' -and -not $DotnetPath) {
  $taskLocal = Join-Path $taskSdkDirectory 'dotnet.exe'
  if (Test-Path -LiteralPath $taskLocal) { $DotnetPath = $taskLocal }
  else { $DotnetPath = (Get-Command dotnet -ErrorAction SilentlyContinue).Source }
}
if ($Action -ne 'Run' -and -not $DotnetPath) { throw "Missing .NET $taskSdkVersion SDK. Specify -DotnetPath or use -InstallSdk for an isolated archive." }
if ($Action -ne 'Run') { $DotnetPath = (Get-Command $DotnetPath -CommandType Application -ErrorAction Stop).Source }
$taskPreviousTelemetry = $env:DOTNET_CLI_TELEMETRY_OPTOUT
$taskPreviousData = $env:THE_ORDER_NATIVE_DATA_DIR
$taskPreviousKind = $env:THE_ORDER_NATIVE_PROFILE_KIND
$taskPreviousFixture = $env:THE_ORDER_NATIVE_FIXTURE_PROFILE
$taskPreviousHost = $env:DOTNET_HOST_PATH
function Invoke-NativeDotnet([string[]]$Arguments) {
  & $DotnetPath @Arguments
  if ($LASTEXITCODE -ne 0) { throw "dotnet failed ($LASTEXITCODE)." }
}
Push-Location $taskNative
try {
  $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
  switch ($Action) {
    'Restore' {
      foreach ($project in 'TheOrder.WinUI/TheOrder.WinUI.csproj','TheOrder.Tests/TheOrder.Tests.csproj') {
        Invoke-NativeDotnet @('restore',$project,'--locked-mode','--configfile','NuGet.Config')
      }
    }
    'Build' { Invoke-NativeDotnet @('build','TheOrder.WinUI/TheOrder.WinUI.csproj','-c',$Configuration,'--no-restore') }
    'Test' {
      if (!$PSBoundParameters.ContainsKey('Configuration')) { $Configuration = 'Release' }
      $filter = 'FullyQualifiedName!~SafeStorageExperimentTests'
      if ($TestClass) {
        $classes = ($TestClass | ForEach-Object { "FullyQualifiedName~TheOrder.Tests.$_." }) -join '|'
        $filter += "&($classes)"
      }
      $null = New-Item -ItemType Directory -Path $OutputDirectory -ErrorAction Stop
      $env:THE_ORDER_NATIVE_PROFILE_KIND = 'Test'
      $env:THE_ORDER_NATIVE_DATA_DIR = Join-Path $OutputDirectory 'profile'
      $env:THE_ORDER_NATIVE_FIXTURE_PROFILE = '0'
      $env:DOTNET_HOST_PATH = $DotnetPath
      $options = @('test','TheOrder.Tests/TheOrder.Tests.csproj','-c',$Configuration,'--no-restore','--filter',$filter,
        '--logger','trx;LogFileName=product.trx','--results-directory',$OutputDirectory,'--','RunConfiguration.TreatNoTestsAsError=true')
      Write-Output "Test results: $OutputDirectory"
      if (!$TestClass -or $TestClass -contains 'WorkerBrokerIntegrationTests') {
        $bridge = Join-Path $taskRepository 'services/bangumi-auth-worker/test/run-client-bridge.mjs'
        & node $bridge --native-product $DotnetPath $OutputDirectory @options
        if ($LASTEXITCODE -ne 0) { throw "Product tests with the local Worker failed ($LASTEXITCODE). See $OutputDirectory." }
      } else { Invoke-NativeDotnet $options }
      [xml]$result = Get-Content -LiteralPath (Join-Path $OutputDirectory 'product.trx') -Raw
      $counts = $result.TestRun.ResultSummary.Counters
      if ([int]$counts.total -le 0 -or $counts.total -ne $counts.passed) { throw "Incomplete product test run. See $OutputDirectory." }
      $executedClasses = $result.TestRun.TestDefinitions.UnitTest.TestMethod.className
      $requiredClasses = if ($TestClass) { $TestClass } else { 'WorkerBrokerIntegrationTests' }
      foreach ($name in $requiredClasses) {
        if ("TheOrder.Tests.$name" -notin $executedClasses) { throw "No result for test class $name. See $OutputDirectory." }
      }
      Write-Output "Passed $($counts.passed)/$($counts.total). Evidence: $OutputDirectory/product.trx"
    }
    'Publish' {
      $null = New-Item -ItemType Directory -Path $OutputDirectory -ErrorAction Stop
      Invoke-NativeDotnet @('publish','TheOrder.WinUI/TheOrder.WinUI.csproj','-c','Release','--no-restore','-p:NativeProductionCandidate=true','-p:NativeMultilingualEnabled=false','-o',$OutputDirectory)
      Write-Output "WinUI Release: $OutputDirectory"
    }
    'Run' {
      if ($AllowProductionProfile -and ($ProfileKind -ne 'Production' -or $FixtureProfile)) { throw '-AllowProductionProfile requires -ProfileKind Production and cannot be used with -FixtureProfile.' }
      if (-not $DataDirectory -and $AllowProductionProfile) { $DataDirectory = Join-Path $env:LOCALAPPDATA 'TheOrder/Profiles/Production' }
      if (-not $DataDirectory) { throw 'Run requires an explicit isolated -DataDirectory, or explicit -AllowProductionProfile -ProfileKind Production.' }
      if (-not [IO.Path]::IsPathFullyQualified($DataDirectory)) { throw 'DataDirectory must be absolute.' }
      $env:THE_ORDER_NATIVE_DATA_DIR = $DataDirectory
      $env:THE_ORDER_NATIVE_PROFILE_KIND = $ProfileKind
      $env:THE_ORDER_NATIVE_FIXTURE_PROFILE = if ($FixtureProfile) { '1' } else { '0' }
      if ($Published -and (-not $PublishedPath -or -not [IO.Path]::IsPathFullyQualified($PublishedPath))) { throw '-Published requires an explicit absolute -PublishedPath to the checkpoint-bound EXE.' }
      if ($PublishedPath -and -not $Published) { throw '-PublishedPath requires -Published.' }
      $taskExe = if ($Published) { $PublishedPath } else { Join-Path $taskNative "TheOrder.WinUI/bin/$Configuration/net10.0-windows10.0.26100.0/win-x64/TheOrder.WinUI.exe" }
      if (-not (Test-Path -LiteralPath $taskExe)) { throw 'Build or publish the candidate first.' }
      # This is the explicitly requested interactive candidate window.
      $taskStart = @{ FilePath=$taskExe; WorkingDirectory=(Split-Path $taskExe); WindowStyle='Normal'; PassThru=$true }
      if ($AllowProductionProfile) { $taskStart.ArgumentList = @('--allow-production-profile') }
      $taskProcess = Start-Process @taskStart
      Write-Output "Candidate PID=$($taskProcess.Id); profile=$ProfileKind; data=$DataDirectory; production authorization=$([bool]$AllowProductionProfile)"
    }
  }
} finally {
  Pop-Location
  if ($null -eq $taskPreviousHost) { Remove-Item Env:DOTNET_HOST_PATH -ErrorAction SilentlyContinue } else { $env:DOTNET_HOST_PATH = $taskPreviousHost }
  if ($null -eq $taskPreviousTelemetry) { Remove-Item Env:DOTNET_CLI_TELEMETRY_OPTOUT -ErrorAction SilentlyContinue } else { $env:DOTNET_CLI_TELEMETRY_OPTOUT = $taskPreviousTelemetry }
  if ($null -eq $taskPreviousData) { Remove-Item Env:THE_ORDER_NATIVE_DATA_DIR -ErrorAction SilentlyContinue } else { $env:THE_ORDER_NATIVE_DATA_DIR = $taskPreviousData }
  if ($null -eq $taskPreviousKind) { Remove-Item Env:THE_ORDER_NATIVE_PROFILE_KIND -ErrorAction SilentlyContinue } else { $env:THE_ORDER_NATIVE_PROFILE_KIND = $taskPreviousKind }
  if ($null -eq $taskPreviousFixture) { Remove-Item Env:THE_ORDER_NATIVE_FIXTURE_PROFILE -ErrorAction SilentlyContinue } else { $env:THE_ORDER_NATIVE_FIXTURE_PROFILE = $taskPreviousFixture }
}
