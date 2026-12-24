[CmdletBinding()]
param([switch]$Offline, [switch]$Package,[switch]$Lab,[switch]$Preview,[switch]$NoTests,[string]$Iscc)
$ErrorActionPreference='Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    if (Test-Path work\dotnet\dotnet.exe) { . .\env.ps1 }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
    $env:DOTNET_NOLOGO='1'
    if (!(Get-Command dotnet -ErrorAction Ignore)) { throw '.NET SDK 10 required' }
    New-Item -ItemType Directory -Path work,dist -Force | Out-Null
    $feed=@()
    if ($Offline) { $feed=@('--source',"$PSScriptRoot\work\nuget") }
    function Invoke-AfterglowBuild {
        & dotnet @args
        if($LASTEXITCODE -ne 0){throw "dotnet $($args[0]) failed"}
    }
    Invoke-AfterglowBuild restore Afterglow.slnx @feed
    Invoke-AfterglowBuild build Afterglow.slnx --no-restore -c Release -warnaserror
    if (!$NoTests) {
        foreach ($suite in 'NetworkTests','CoreTests','RulesTests','ActionsTests','AdvisorTests','FieldTests','DesktopTests') {
            Write-Host "Testing $suite"
            Invoke-AfterglowBuild run --no-build --project "tests\$suite" -c Release
        }
    }
    if ($Package) {
        if (!$Iscc){$Iscc="$PSScriptRoot\work\inno\tools\ISCC.exe"}
        if (!(Test-Path -LiteralPath $Iscc)){throw 'Supply -Iscc with the path of Inno Setup 6.7.3 ISCC.exe'}
        $stage=Join-Path "$PSScriptRoot\work" ("release-"+[guid]::NewGuid().ToString("N"))
        New-Item -ItemType Directory -Path $stage|Out-Null
        foreach ($name in 'Agent','Afterglow','Limiter') {
            $dest=if ($name -eq 'Limiter'){Join-Path $stage Limiter}else{$stage}
            Invoke-AfterglowBuild publish "src\$name\$name.csproj" -c Release -r win-x64 --self-contained true '-p:DebugType=None' '-p:DebugSymbols=false' -o $dest @feed
        }
        if(Test-Path docs\UserGuide.md){Copy-Item docs\UserGuide.md "$stage\UserGuide.md"}
        Copy-Item -LiteralPath licenses -Destination "$stage\licenses" -Recurse
        $started=[DateTime]::UtcNow.AddSeconds(-2)
        & $Iscc /Q "/DSourceRoot=$stage" "$PSScriptRoot\installer\Afterglow.iss"
        if ($LASTEXITCODE -ne 0){throw 'Installer compilation failed'}
        if ((Get-Item dist\Afterglow-Setup-0.2.0-x64.exe).LastWriteTimeUtc -lt $started){throw 'Installer was not updated'}
        $stage | Set-Content work\last-build.txt -Encoding utf8
        Get-FileHash dist\Afterglow-Setup-0.2.0-x64.exe -Algorithm SHA256 | Format-List
    }
    if ($Lab) {
        $id=[guid]::NewGuid().ToString('N')
        $stage=Join-Path "$PSScriptRoot\work" "lab-$id"
        $runner=Join-Path "$PSScriptRoot\work" "runner-$id"
        Invoke-AfterglowBuild publish src\Probe\Probe.csproj -c Release -r win-x64 --self-contained false '-p:DebugType=None' '-p:DebugSymbols=false' -o $stage @feed
        $pin=(Get-FileHash -LiteralPath "$stage\Afterglow.Probe.exe" -Algorithm SHA256).Hash
        Invoke-AfterglowBuild publish src\Afterglow\Afterglow.csproj -c Release -r win-x64 --self-contained true '-p:FieldLab=true' "-p:ProbeHash=$pin" '-p:DebugType=None' '-p:DebugSymbols=false' -o $stage @feed
        Invoke-AfterglowBuild publish tests\FieldRun\FieldRun.csproj -c Release -r win-x64 --self-contained false "-p:ProbeHash=$pin" '-p:DebugType=None' '-p:DebugSymbols=false' -o $runner @feed
        Copy-Item -LiteralPath "$stage\Afterglow.Probe.exe" -Destination $runner
        Copy-Item -LiteralPath docs\Lab-0.3.1.md -Destination "$stage\UserGuide.md"
        Copy-Item -LiteralPath licenses -Destination "$stage\licenses" -Recurse
        $zip=Join-Path "$PSScriptRoot\dist" "Afterglow-Lab-0.3.1-x64.zip"
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::CreateFromDirectory($stage,"$stage.zip",[System.IO.Compression.CompressionLevel]::Fastest,$false)
        Copy-Item -LiteralPath "$stage.zip" -Destination $zip -Force
        $stage | Set-Content work\last-lab.txt -Encoding utf8
        $runner | Set-Content work\last-runner.txt -Encoding utf8
        Get-FileHash $zip -Algorithm SHA256 | Format-List
    }
    if ($Preview) {
        $stage=Join-Path "$PSScriptRoot\work" ("preview-"+[guid]::NewGuid().ToString("N"))
        Invoke-AfterglowBuild publish src\Afterglow\Afterglow.csproj -c Release -r win-x64 --self-contained true '-p:ObservationOnly=true' '-p:DebugType=None' '-p:DebugSymbols=false' -o $stage @feed
        Copy-Item docs\UserGuide.md "$stage\UserGuide.md"
        Copy-Item -LiteralPath licenses -Destination "$stage\licenses" -Recurse
        $zip=Join-Path "$PSScriptRoot\dist" "Afterglow-Preview-0.2.0-x64.zip"
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::CreateFromDirectory($stage,"$stage.zip",[System.IO.Compression.CompressionLevel]::Fastest,$false)
        Copy-Item -LiteralPath "$stage.zip" -Destination $zip -Force
        $stage | Set-Content work\last-preview.txt -Encoding utf8
        Get-FileHash $zip -Algorithm SHA256 | Format-List
    }
}finally{Pop-Location}
