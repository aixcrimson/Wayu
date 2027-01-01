#Requires -Version 7.0
# Build the Windows installer from the exact same files as the portable ZIP.
param([string] $PackageDirectory, [string[]] $UpgradeZipPaths = @())
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Package.ps1"
$root = Split-Path -Parent $PSScriptRoot
$art = if ($PackageDirectory) { (Get-Item -LiteralPath $PackageDirectory).FullName } else { Join-Path $root 'artifacts' }
$version = ([xml][IO.File]::ReadAllText((Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
if ($version -cnotmatch '^\d+\.\d+\.\d+$') { throw 'Expected a stable version.' }
$app = Join-Path $art 'Wayu'
$zip = Join-Path $art "Wayu-$version-win-x64.zip"
$target = Join-Path $art "Wayu-$version-Setup.exe"
Assert-WayuPackage -Folder $app -Zip $zip
foreach ($dir in $art,$app) {
    if ((Get-Item -LiteralPath $dir).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected link.' }
}
if (Test-Path -LiteralPath (Join-Path $root 'public') -PathType Container) {
    . "$PSScriptRoot\PublicGuard.ps1"
    Assert-WayuReleaseLanguage -Source $root
    Assert-WayuEmbeddedLanguage ([IO.File]::ReadAllBytes((Join-Path $app 'Wayu.dll'))) $root
}
$cache = Get-WayuSetupCache -Artifacts (Join-Path $root 'artifacts')
Assert-WayuRuntimeSpecs
foreach ($item in $WayuRuntimes) {
    $file = Join-Path $cache $item.Name
    if ((Test-Path -LiteralPath $file) -and (Get-FileHash -LiteralPath $file).Hash -cne $item.Hash) {
        throw "Invalid cached runtime: $file"
    }
}
$build = (New-Item -ItemType Directory -Path (Join-Path $art ('installer-' + [Guid]::NewGuid().ToString('N')))).FullName
$inno = Get-WayuCompiler $cache $build
$compiler = $inno.Compiler
$language = $inno.Language
$script = Join-Path $PSScriptRoot 'Wayu.iss'
foreach ($pin in $WayuSarFiles[0].Name,$WayuSarFiles[0].Hash) {
    foreach ($source in $script,(Join-Path $root 'src/Wayu/SarDriverProvision.cs')) {
        if (!(Select-String -LiteralPath $source -SimpleMatch -CaseSensitive $pin)) { throw 'SAR installer and app pins differ.' }
    }
}
$source = Get-Content -LiteralPath $script -Raw
$allowed = @(
    "if NeedDesktop then Downloads.Add(DesktopUrl, 'desktop.exe', DesktopHash);"
    "if NeedVc then Downloads.Add(VcUrl, 'vc.exe', VcHash);"
)
foreach ($line in $allowed) {
    if ([regex]::Matches($source, '(?m)^\s*' + [regex]::Escape($line) + '\s*$').Count -ne 1) { throw 'Unexpected runtime queue.' }
    $source = $source.Replace($line, '')
}
$source = $source -replace '\b(?:SarPage|Added|Originals)\.Add\(', ''
if ($source -notmatch '(?m)^\s*Downloads\.Clear;\s*$' -or
    $source -notmatch "(?m)^\s*DesktopUrl = '\{#DesktopUrl\}';\s*$" -or
    $source -notmatch "(?m)^\s*VcUrl = '\{#VcUrl\}';\s*$" -or
    $source -match 'DownloadTemporaryFile|Flags:[^;\r\n]*\bdownload\b|\.\s*Add\w*\s*\(' -or
    [regex]::Matches($source, '(?i)CreateDownloadPage|TDownloadWizardPage|\.\s*Download\b').Count -ne 3) {
    throw 'Unexpected installer download.'
}
$include = Join-Path $build 'files.iss'
$lines = foreach ($name in $WayuPackage) {
    $path = $name.Replace('/','\')
    $parent = [IO.Path]::GetDirectoryName($path)
    $dir = if ($parent) { '{app}\' + $parent } else { '{app}' }
    'Source: "' + (Join-Path $app $path) + '"; DestDir: "' + $dir + '"; Flags: ignoreversion'
}
Set-Content -LiteralPath $include -Value $lines -Encoding utf8BOM
$backupList = Join-Path $build 'backup.iss'
@(
    $WayuPackage | ForEach-Object { "    SaveOriginal('$($_.Replace('/','\'))');" }
    $WayuRetiredFiles | ForEach-Object { "    RetireOriginal('$($_.Replace('/','\'))');" }
) | Set-Content -LiteralPath $backupList -Encoding utf8BOM
$arguments = @('/Q',"/DWayuVersion=$version","/DOutput=$build","/DChinese=$language","/DFileList=$include","/DBackupList=$backupList")
foreach ($item in $WayuRuntimes) {
    $arguments += "/D$($item.Kind)Url=$($item.Url)"
    $arguments += "/D$($item.Kind)Hash=$($item.Hash)"
}
# Separate staging-only build. No elevation, shortcuts, uninstaller, registry writes or runtime installation.
$testId = [Guid]::NewGuid().ToString('N')
$testArgs = @('/DWayuCheck=1', "/DTestId=$testId")
& $compiler @arguments @testArgs $script
if ($LASTEXITCODE) { throw 'Cannot build setup check.' }
$testFile = Join-Path $build 'TestSetup.exe'
$failureMarkers = @{
    corrupt = 'Runtime hash mismatch: desktop.exe'
    download_fail = 'Runtime download failed:'
    cancel = 'Runtime download canceled.'
    second_fail = 'Runtime download failed: Simulated second transfer failure'
}
function Assert-WayuRuntimeTest([string] $LogPath, [string] $Scenario) {
    $lines = Get-Content -LiteralPath $LogPath
    if ($failureMarkers.ContainsKey($Scenario) -and !($lines | Select-String -SimpleMatch $failureMarkers[$Scenario])) {
        throw "Missing failure marker for $Scenario. See $LogPath."
    }
    if ($Scenario -eq 'second_fail' -and !($lines | Select-String -SimpleMatch 'Runtime staged: desktop.exe')) {
        throw 'First download was not staged.'
    }
    $rounds = if ($Scenario -eq 'none') { 0 } elseif ($Scenario -eq 'retry') { 2 } else { 1 }
    if (@($lines | Select-String -SimpleMatch 'Runtime queue prepared.').Count -ne $rounds) { throw "Wrong queue count: $LogPath" }
    foreach ($item in $WayuRuntimes) {
        $expected = [int]($Scenario -in 'both','retry' -or $Scenario -eq $item.Kind)
        foreach ($marker in 'Verified runtime: ', 'Runtime simulated install: ') {
            if (@($lines | Select-String -SimpleMatch ($marker + $item.Name)).Count -ne $expected) {
                throw "Unexpected $($item.Kind) action in $Scenario. See $LogPath."
            }
        }
    }
    Write-Host "Offline prerequisite check passed ($Scenario)."
}
foreach ($scenario in 'corrupt','download_fail','cancel','second_fail','retry','both','desktop','vc','none') {
    $log = Join-Path $build "$scenario.log"
    $dir = Join-Path $build "runtime-$scenario"
    $check = Start-Process -FilePath $testFile -WindowStyle Hidden -Wait -PassThru -ArgumentList @(
        '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/RUNTIMETEST=$scenario",('/DIR="' + $dir + '"'),('/LOG="' + $log + '"'))
    $failed = $failureMarkers.ContainsKey($scenario)
    if (($check.ExitCode -eq 0) -eq $failed) { throw "Unexpected exit $($check.ExitCode). See $log." }
    Assert-WayuRuntimeTest $log $scenario
    if ($failed) {
        if (Test-Path -LiteralPath (Join-Path $dir 'Wayu.exe')) { throw 'Installed despite runtime failure.' }
    } else { Assert-WayuPackage -Folder $dir -Zip $zip }
}
$sarScenarios = @('selected','declined','present','corrupt','cancel','failed','reboot')
foreach ($scenario in $sarScenarios) {
    $sarLog = Join-Path $build "sar-$scenario.log"
    $sarInstall = Join-Path $build "sar-$scenario"
    $start = [Diagnostics.ProcessStartInfo]::new($testFile)
    $start.UseShellExecute = $false; $start.WindowStyle = 'Hidden'
    foreach ($arg in '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/RUNTIMETEST=none',"/SARTEST=$scenario","/DIR=$sarInstall","/LOG=$sarLog") { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    if (!$process.WaitForExit(90000) -or $process.ExitCode -ne 0) { throw "SAR optional scenario failed: $scenario" }
    $expected = switch ($scenario) {
        'selected' { 'SAR simulated exit: 0' }
        'declined' { 'SAR optional installation skipped.' }
        'present' { 'SAR optional installation skipped.' }
        'corrupt' { 'SAR MSI hash mismatch.' }
        'cancel' { 'SAR simulated exit: 1602' }
        'failed' { 'SAR simulated exit: 1603' }
        'reboot' { 'SAR simulated exit: 3010' }
    }
    if (!(Select-String -LiteralPath $sarLog -SimpleMatch $expected)) { throw "Missing SAR result $scenario. See $sarLog." }
    Assert-WayuPackage -Folder $sarInstall -Zip $zip
    Write-Host "SAR optional component check passed ($scenario; no driver execution)."
}
# Seed both layouts from the current test fixture and each supplied previous ZIP.
# No app launch, machine registration, driver execution or system runtime changes.
foreach ($oldZip in (@($zip) + $UpgradeZipPaths)) {
    $old = Get-Item -LiteralPath $oldZip
    if ($old.Name -notmatch '^Wayu-(\d+\.\d+\.\d+)-win-x64\.zip$') { throw 'Unexpected prior archive.' }
    $oldVersion = $Matches[1]
    foreach ($mode in 'installed','portable','rollback-installed','rollback-portable',
                      'download_fail-installed','download_fail-portable','corrupt-installed','corrupt-portable') {
        $kind = $mode.Split('-')[-1]
        $rollback = $mode.StartsWith('rollback-')
        $scenario = if ($mode -match '^(download_fail|corrupt)-') { $Matches[1] }
                    elseif ($oldZip -eq $zip -and !$rollback) { if ($kind -eq 'installed') { 'vc' } else { 'desktop' } }
                    else { 'none' }
        $failure = $rollback -or $failureMarkers.ContainsKey($scenario)
        $prior = Join-Path $build "upgrade-$oldVersion-$mode"
        [IO.Compression.ZipFile]::ExtractToDirectory($old.FullName,$prior)
        $legacyExe = Get-Item -LiteralPath (Join-Path $prior 'Wayu.exe')
        if ($legacyExe.VersionInfo.ProductVersion.Split('+')[0] -cne $oldVersion) { throw 'Prior executable version mismatch.' }
        if ($oldZip -eq $zip) { [IO.File]::WriteAllText((Join-Path $prior 'Wayu.dll'), 'old version') }
        if ($kind -eq 'installed') {
            $runtimeDir = Join-Path $prior 'runtimes'
            if (Test-Path -LiteralPath $runtimeDir) {
                $folder = Get-Item -LiteralPath $runtimeDir -Force
                if ($folder.Parent.FullName -ne $prior -or $folder.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
                    (Get-ChildItem -LiteralPath $runtimeDir -Recurse -Force -Attributes ReparsePoint)) { throw 'Unexpected legacy runtime path.' }
                Remove-Item -LiteralPath $folder.FullName -Recurse -Force
            }
        }
        $sentinel = Join-Path $prior 'user-note.txt'
        [IO.File]::WriteAllText($sentinel,'synthetic unrelated user content')
        $before = @{}
        Get-ChildItem -LiteralPath $prior -Recurse -File | ForEach-Object { $before[[IO.Path]::GetRelativePath($prior,$_.FullName).Replace('\','/')] = (Get-FileHash -LiteralPath $_.FullName).Hash }
        $log = Join-Path $build "upgrade-$oldVersion-$mode.log"
        $start = [Diagnostics.ProcessStartInfo]::new($testFile)
        $start.UseShellExecute = $false; $start.WindowStyle = 'Hidden'
        $silent = if ($oldZip -eq $zip) { '/VERYSILENT' } else { '/SILENT' }
        foreach ($arg in $silent,'/NORESTART','/NOCANCEL','/SUPPRESSMSGBOXES',"/WAYUUPDATE=$kind","/DIR=$prior","/LOG=$log","/RUNTIMETEST=$scenario","/SARTEST=selected") {
            $start.ArgumentList.Add($arg)
        }
        if ($rollback) { $start.ArgumentList.Add('/FAILUPDATE=1') }
        if ($oldZip -eq $zip -and !$failure) {
            $mutex = [Threading.Mutex]::new($false, "Local\WayuCheck$testId")
            try {
                $locked = [IO.File]::OpenRead($testFile)
                try { $process = [Diagnostics.Process]::Start($start) } finally { $locked.Dispose() }
                Start-Sleep -Milliseconds 1200
            } finally { $mutex.Dispose() }
        } else { $process = [Diagnostics.Process]::Start($start) }
        if (!$process.WaitForExit(90000) -or ($process.ExitCode -eq 0) -eq $failure) { throw "Upgrade $oldVersion $mode failed. See $log." }
        Assert-WayuRuntimeTest $log $scenario
        if ($rollback -and !(Select-String -LiteralPath $log -SimpleMatch 'Wayu.deps.json')) { throw 'Failed before rollback.' }
        if ($failure) {
            $after = @{}
            Get-ChildItem -LiteralPath $prior -Recurse -File | ForEach-Object { $after[[IO.Path]::GetRelativePath($prior,$_.FullName).Replace('\','/')] = (Get-FileHash -LiteralPath $_.FullName).Hash }
            if ($after.Count -ne $before.Count) { throw 'Upgrade rollback left files.' }
            foreach ($name in $before.Keys) { if($after[$name] -cne $before[$name]){ throw "Rollback changed $name." } }
        } else {
            foreach ($name in $WayuRetiredFiles) {
                if (Test-Path -LiteralPath (Join-Path $prior $name)) { throw "Update left retired file $name." }
            }
            foreach ($name in $WayuPackage) {
                if ((Get-FileHash -LiteralPath (Join-Path $prior $name)).Hash -cne (Get-FileHash -LiteralPath (Join-Path $app $name)).Hash) { throw "Update changed $name." }
            }
            foreach ($name in $before.Keys) {
                if ($name -cnotin $WayuPackage -and $name -cnotin $WayuRetiredFiles -and (Get-FileHash -LiteralPath (Join-Path $prior $name)).Hash -cne $before[$name]) {throw "Update changed unrelated $name."}
            }
            if (!(Select-String -LiteralPath $log -SimpleMatch 'SAR optional installation skipped.')) { throw 'The legacy update attempted a driver install.' }
        }
        Write-Host "Verified $oldVersion payload migration ($mode; isolated installer simulation)."
    }
}
$timer = [Diagnostics.Stopwatch]::StartNew()
& $compiler @arguments $script
Write-Host "Setup compilation: $($timer.Elapsed)"
if ($LASTEXITCODE) { throw 'Cannot build Windows installer.' }
$setup = Join-Path $build ([IO.Path]::GetFileName($target))
Assert-WayuSetup -Path $setup -Version $version
Move-Item -LiteralPath $setup -Destination $target -Force
Get-FileHash -LiteralPath $target
