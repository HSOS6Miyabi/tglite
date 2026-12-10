param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$release = Join-Path $PWD 'release'
$bundle = @(Get-ChildItem $release -Filter '*.msixbundle' -File | Select-Object -First 1)
if ($bundle.Count -ne 1) { throw 'Missing MSIXBundle for installation test.' }
$certificateFile = Join-Path $release 'TGLite-Signing-Certificate.cer'
if (-not (Test-Path $certificateFile)) { throw 'Missing public signing certificate.' }

Import-Certificate -FilePath $certificateFile -CertStoreLocation 'Cert:\CurrentUser\TrustedPeople' | Out-Null
$dependencyZip = @(Get-ChildItem $release -Filter '*-dependencies.zip' -File | Select-Object -First 1)
$dependencies = @()
if ($dependencyZip.Count -eq 1) {
    $target = Join-Path $env:RUNNER_TEMP 'tglite-package-dependencies'
    Expand-Archive -LiteralPath $dependencyZip[0].FullName -DestinationPath $target -Force
    $dependencies = @(Get-ChildItem $target -File | Select-Object -ExpandProperty FullName)
}

if ($dependencies.Count -gt 0) {
    Add-AppxPackage -Path $bundle[0].FullName -DependencyPath $dependencies -ErrorAction Stop
}
else {
    Add-AppxPackage -Path $bundle[0].FullName -ErrorAction Stop
}

$app = Get-AppxPackage -Name 'HSOS6Miyabi.TGLite' | Select-Object -First 1
if ($null -eq $app) { throw 'Windows failed to register the installed TGLite application.' }
if ($app.Publisher -cne $env:TGLITE_CERT_SUBJECT) { throw 'Installed package publisher differs from PFX.' }
if ($app.Version.ToString() -ne $env:TGLITE_PACKAGE_VERSION) { throw 'Installed package version differs from build version.' }
Write-Host 'PASS Windows MSIXBundle installation and package registration'

$exe = Join-Path $app.InstallLocation 'Telegram.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw 'Windows package does not contain Telegram.exe.' }
# Verify process startup on every runner. Only an interactive desktop can verify a visible window.
$launchResult = 'skipped'
$interactiveDesktop = $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -and
    [Environment]::UserInteractive -and
    [System.Diagnostics.Process]::GetCurrentProcess().SessionId -ne 0

$launchTime = Get-Date
$started = Start-Process -FilePath $exe -PassThru -ErrorAction Stop
try {
    if ($started.WaitForExit(20000)) {
        $exitCode = '0x{0:X8}' -f $started.ExitCode
        Get-WinEvent -FilterHashtable @{LogName = 'Application'; Id = 1000; StartTime = $launchTime} -ErrorAction SilentlyContinue |
            Where-Object { $_.Message -match 'Telegram\.exe' } |
            Select-Object -First 5 | Format-List TimeCreated, Message | Out-Host
        throw "TGLite terminated during startup with exit code $exitCode."
    }
    Write-Host 'PASS Windows packaged process startup (20 seconds)'
    if ($interactiveDesktop) {
        $started.Refresh()
        if ($started.MainWindowHandle -eq [IntPtr]::Zero) { throw 'TGLite did not create a main window.' }
        $launchResult = 'passed'
        Write-Host 'PASS Windows packaged application window'
    }
    else {
        Write-Host 'SKIP visible window verification: an interactive desktop runner is required.'
    }
}
finally {
    if (-not $started.HasExited) { Stop-Process -Id $started.Id -Force -ErrorAction SilentlyContinue }
    $started.Dispose()
}

$testDcResult = if ($env:TGLITE_TEST_DC_STATUS -eq 'success') { 'passed' } else { 'failed' }
$result = [ordered]@{
    automated = [ordered]@{
        source_validation = 'passed'
        csharp_and_xaml_syntax = 'passed'
        tdlib_native_interface = 'passed'
        tdlib_test_dc_authorization = $testDcResult
        tdlib_test_dc_saved_messages = $testDcResult
        signed_msixbundle = 'passed'
        windows_installation = 'passed'
        windows_process_startup = 'passed'
        windows_launch = $launchResult
    }
    test_dc_note = if ($testDcResult -eq 'passed') { 'Login and Saved Messages confirmed on test DC' } else { 'Test DC login and message checks did not pass; refer to the workflow log' }
    requires_manual_testing = @(
        if ($launchResult -eq 'skipped') { 'Packaged application launch in an interactive Windows session' }
        'Windows interface navigation and appearance',
        'Production Telegram account login and two-factor authentication',
        'Real account message synchronization and media transfers',
        'Voice calls, video calls and device permissions',
        'Advertising and Premium display during extended use'
    )
}
$result | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $release 'TEST-RESULTS.json') -Encoding utf8

$metadataPath = Join-Path $release 'BUILD-INFO.json'
$metadata = Get-Content $metadataPath -Raw | ConvertFrom-Json
$metadata.checks = @($metadata.checks) + @('TDLib native JSON interface', 'Windows package installation', 'Windows packaged process startup (20 seconds)')
if ($launchResult -eq 'passed') {
    $metadata.checks = @($metadata.checks) + @('Windows packaged application launch')
}
if ($testDcResult -eq 'passed') {
    $metadata.checks = @($metadata.checks) + @('Telegram test DC authorization and Saved Messages')
}
$metadata | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $metadataPath -Encoding utf8

$hashes = @(Get-ChildItem -LiteralPath $release -File |
    Where-Object { $_.Name -ne 'SHA256SUMS.txt' } |
    Sort-Object Name |
    ForEach-Object {
        $sha = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        "$sha  $($_.Name)"
    })
$hashes | Set-Content -LiteralPath (Join-Path $release 'SHA256SUMS.txt') -Encoding ascii

Write-Host 'PASS release test results and checksum files'
