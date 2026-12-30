#Requires -Version 7.0
# Verify signed Microsoft originals before building the standalone offline installer.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Package.ps1"
$root = Split-Path -Parent $PSScriptRoot
$art = Join-Path $root 'artifacts'
$version = ([xml][IO.File]::ReadAllText((Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
if ($version -cnotmatch '^\d+\.\d+\.\d+$') { throw 'Expected a stable version.' }
$target = Join-Path $art 'Wayu-Runtime-Setup.exe'
Assert-WayuRuntimeSpecs
$cache = Get-WayuSetupCache -Artifacts (Join-Path $root 'artifacts')
$runtimes = Get-WayuRuntimeFiles -Cache $cache
$build = (New-Item -ItemType Directory -Path (Join-Path $art ('installer-' + [Guid]::NewGuid().ToString('N')))).FullName
$inno = Get-WayuCompiler $cache $build
$compiler = $inno.Compiler
$language = $inno.Language
$script = Join-Path $PSScriptRoot 'WayuRuntime.iss'
if (Select-String -LiteralPath $script -SimpleMatch '{app}') { throw 'Runtime installer must not use an app directory.' }
$arguments = @('/Q',"/DWayuVersion=$version","/DOutput=$build","/DChinese=$language")
foreach ($item in $WayuRuntimes) {
    $arguments += "/D$($item.Kind)File=$($runtimes[$item.Kind])"
    $arguments += "/D$($item.Kind)Hash=$($item.Hash)"
    Write-Host "Verified Microsoft Corporation signature: $($item.Name) $($item.Hash)"
}
& $compiler @arguments '/DWayuCheck=1' $script
if ($LASTEXITCODE) { throw 'Cannot build runtime test.' }
foreach ($scenario in 'corrupt','both','desktop','vc','none') {
    $log = Join-Path $build "$scenario.log"
    $test = Start-Process -FilePath (Join-Path $build 'TestRuntimeSetup.exe') -WindowStyle Hidden -Wait -PassThru -ArgumentList @(
        '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/RUNTIMETEST=$scenario",('/LOG="' + $log + '"'))
    if (($test.ExitCode -eq 0) -eq ($scenario -eq 'corrupt') -or
        ($scenario -eq 'corrupt' -and !(Select-String -LiteralPath $log -SimpleMatch 'Runtime hash mismatch: desktop.exe'))) {
        throw "Runtime check failed. See $log."
    }
    foreach ($item in $WayuRuntimes) {
        $expected = [int]($scenario -eq 'both' -or $scenario -eq $item.Kind)
        foreach ($marker in 'Verified runtime: ', 'Runtime simulated install: ') {
            if (@(Select-String -LiteralPath $log -SimpleMatch ($marker + $item.Name)).Count -ne $expected) {
                throw "Unexpected runtime action. See $log."
            }
        }
    }
    Write-Host "Offline installer check passed ($scenario)."
}
$timer = [Diagnostics.Stopwatch]::StartNew()
& $compiler @arguments $script
if ($LASTEXITCODE) { throw 'Cannot build runtime installer.' }
Write-Host "Runtime installer compilation: $($timer.Elapsed)"
$setup = Join-Path $build 'Wayu-Runtime-Setup.exe'
Assert-WayuRuntimeSetup -Path $setup -Version $version
Move-Item -LiteralPath $setup -Destination $target -Force
Write-Host "$((Get-Item -LiteralPath $target).Length) bytes, SHA-256 $((Get-FileHash -LiteralPath $target).Hash)"
$folder = Get-Item -LiteralPath $build
if ($folder.Parent.FullName -ne $art -or $folder.Name -cnotmatch '^installer-[a-f0-9]{32}$' -or
    $folder.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or (Get-ChildItem -LiteralPath $build -Recurse -Force -Attributes ReparsePoint)) {
    throw 'Unexpected staging path.'
}
Remove-Item -LiteralPath $folder.FullName -Recurse -Force
