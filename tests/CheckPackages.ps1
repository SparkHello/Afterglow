[CmdletBinding()]
param([switch]$Smoke,[switch]$PreviewOnly,[switch]$Lab)
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    if (Test-Path work\dotnet\dotnet.exe) { . .\env.ps1 }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $base = Join-Path (Get-Location).Path ('work\verification-' + [guid]::NewGuid().ToString('N'))
    if ($Lab) { $PreviewOnly=$true }
    $installer = if(!$PreviewOnly){ (Get-Content -LiteralPath work\last-build.txt -Encoding utf8).Trim() }
    $expected = if ($Lab) { (Get-Content -LiteralPath work\last-lab.txt -Encoding utf8).Trim() } else { (Get-Content -LiteralPath work\last-preview.txt -Encoding utf8).Trim() }
    $preview = Join-Path $base 'unpacked'
    $archive = if ($Lab){ (Resolve-Path -LiteralPath dist\Afterglow-Lab-0.3.2-x64.zip).Path }else{ (Resolve-Path -LiteralPath dist\Afterglow-Preview-0.2.0-x64.zip).Path }
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $preview)
    foreach ($payload in 'Afterglow.exe','Afterglow.dll','Afterglow.deps.json','UserGuide.md','licenses\NOTICE.txt','Afterglow.Rules.dll','SQLitePCLRaw.provider.winsqlite3.dll') {
        if (!$PreviewOnly -and !(Test-Path -LiteralPath (Join-Path $installer $payload))) { throw "Installer staging incomplete at $payload" }
        if ((Get-FileHash -LiteralPath (Join-Path $preview $payload)).Hash -ne (Get-FileHash -LiteralPath (Join-Path $expected $payload)).Hash) { throw "Archive mismatch at $payload" }
    }
    foreach ($payload in 'Afterglow.Agent.exe','Afterglow.Agent.dll','Limiter\Afterglow.Limiter.exe') {
        if (!$PreviewOnly -and !(Test-Path -LiteralPath (Join-Path $installer $payload))) { throw "Missing installer component $payload" }
        if (Test-Path -LiteralPath (Join-Path $preview $payload)) { throw "Unexpected preview component $payload" }
    }
    if ($Lab) {
        if ((Get-FileHash "$preview\Afterglow.Probe.exe").Hash -ne (Get-FileHash "$expected\Afterglow.Probe.exe").Hash) {throw "Helper mismatch"}
        if (Test-Path "$preview\Afterglow.FieldRun.exe") {throw "Unexpected field driver"}
        if ((Get-Item "$preview\Afterglow.exe").VersionInfo.FileVersion -notlike '0.3.2*') {throw "Unexpected version"}
        # The helper is launched from an elevated process whose DOTNET_ROOT may
        # point at this folder. It must carry its own runtime and fail on the
        # usage check (exit 11), not sit in a missing-runtime error dialog.
        $psi = [System.Diagnostics.ProcessStartInfo]::new("$preview\Afterglow.Probe.exe")
        $psi.UseShellExecute = $false
        $psi.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
        $psi.Environment["DOTNET_ROOT"] = $preview
        $psi.Environment["DOTNET_ROOT_X64"] = $preview
        $probe = [System.Diagnostics.Process]::Start($psi)
        if (!$probe.WaitForExit(15000)) { try { $probe.Kill() } catch { }; throw 'Self-contained helper check timed out' }
        if ($probe.ExitCode -ne 11) { throw "Unexpected helper usage exit code $($probe.ExitCode)" }
    }
    $targets = @($preview)
    if (!$PreviewOnly) { $targets+=$installer }
    if (Get-ChildItem -LiteralPath $targets -Recurse -File | Where-Object { $_.Extension -in '.pdb','.log','.sqlite','.tmp' -or $_.Name -eq 'settings.json' }) { throw 'Unexpected local data in package' }
    foreach ($flavor in 'installer','preview') {
        if ($PreviewOnly -and $flavor -eq 'installer'){continue}
        $where = if ($flavor -eq 'installer') { $installer } else { $preview }
        $runner = Join-Path $base $flavor
        $null = New-Item -ItemType Directory -Path $runner
        Copy-Item -Path tests\DesktopTests\bin\Release\net10.0-windows\* -Destination $runner
        Copy-Item -Path "$where\Afterglow*.dll" -Destination $runner -Force
        $command = Join-Path $runner 'DesktopTests.dll'
        Write-Host "Testing $flavor managed desktop assemblies"
        if ($Lab) {
            $probeHash = (Get-FileHash -LiteralPath "$preview\Afterglow.Probe.exe" -Algorithm SHA256).Hash
            & dotnet $command --expect-preview --expect-lab --expected-probe-hash $probeHash
        } else { & dotnet $command "--expect-$flavor" }
        if ($LASTEXITCODE -ne 0) { throw "UI verification failed for $flavor" }
        if ($Smoke -and $flavor -eq 'preview') {
            & dotnet $command --expect-preview --smoke
            if ($LASTEXITCODE -ne 0) { throw 'Tray smoke test failed' }
        }
    }
    Write-Host 'PASS requested package checks. No installation or elevated operation performed.'
} finally { Pop-Location }
