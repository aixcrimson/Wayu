. "$PSScriptRoot\SetupDependencies.ps1"

# The installed/update payload carries the optional signed SAR MSI and its source/licenses.
# The portable ZIP contains exactly the same 65 files as the application directory.
$WayuGuides = @(
    'README.md', 'LICENSE', 'CHANGELOG.md', 'docs/start.md', 'docs/chat.md', 'docs/voice.md',
    'docs/dictation.md', 'docs/privacy.md', 'docs/faq.md', 'docs/images/captions.svg', 'docs/images/routing.svg',
    'support/README.md', 'support/qq-group.txt', 'support/codes/qq.png', 'support/codes/alipay.png', 'support/codes/wechat.png'
)
$WayuRetiredFiles = @('Clipper2Lib.dll', 'RapidOcrNet.dll', 'licenses/Clipper2.txt', 'licenses/RapidOcrNet.txt')

$WayuPackage = $WayuGuides + @(
    'THIRD-PARTY.md', 'Wayu.exe', 'Wayu.dll', 'Wayu.deps.json', 'Wayu.runtimeconfig.json',
    'libSkiaSharp.dll', 'Microsoft.ML.OnnxRuntime.dll', 'NAudio.Core.dll',
    'NAudio.Wasapi.dll', 'onnxruntime_providers_shared.dll', 'onnxruntime_providers_shared.lib',
    'onnxruntime.dll', 'onnxruntime.lib', 'SkiaSharp.dll', 'System.Numerics.Tensors.dll',
    'licenses/NAudio.txt', 'licenses/Numerics-Notices.txt', 'licenses/Numerics.txt',
    'licenses/ONNX-Notices.txt', 'licenses/ONNX-Runtime.txt',
    'licenses/PaddleOCR.txt', 'licenses/PaddleOCR-Notice.txt', 'licenses/Silero.txt',
    'licenses/SkiaSharp-Notices.txt', 'licenses/SkiaSharp.txt',
    'SharpGen.Runtime.dll', 'SharpGen.Runtime.COM.dll',
    'Vortice.Direct3D11.dll', 'Vortice.DirectX.dll', 'Vortice.DXGI.dll', 'Vortice.Mathematics.dll',
    'licenses/SharpGenTools.txt',
    'licenses/Vortice.Windows.txt', 'licenses/Vortice.Mathematics.txt',
    'models/silero_vad.onnx', 'models/zh.onnx', 'models/zh.txt',
    'audio-host/Wayu.AudioHost.exe','audio-host/Wayu.AudioHost.dll','audio-host/Wayu.AudioHost.deps.json',
    'audio-host/Wayu.AudioHost.runtimeconfig.json','audio-host/NAudio.Core.dll','audio-host/NAudio.Wasapi.dll',
    'audio-host/System.Numerics.Tensors.dll'
) + @($WayuSarFiles.Path) + @($WayuSarLicenses.Path)
function Assert-WayuSetup {
    param([Parameter(Mandatory)][string] $Path, [Parameter(Mandatory)][string] $Version)
    $file = Get-Item -LiteralPath $Path
    if ($file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or $file.Name -cne "Wayu-$Version-Setup.exe" -or
        $file.VersionInfo.ProductVersion.Trim() -cne $Version -or $file.VersionInfo.FileVersion.Trim() -cne "$Version.0") {
        throw 'Unexpected installer filename or version.'
    }
}
function Assert-WayuPackage {
    param([Parameter(Mandatory)][string] $Folder, [string] $Zip)
    $paths = @(Get-ChildItem -LiteralPath $Folder -Recurse -Force | ForEach-Object {
        if ($_.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected package link.' }
        if (!$_.PSIsContainer) { [IO.Path]::GetRelativePath($Folder, $_.FullName).Replace('\','/') }
    })
    if (Compare-Object -CaseSensitive $WayuPackage $paths) { throw 'Package differs from the exact list in Package.ps1.' }
    Assert-WayuSarPayload $Folder
    if (!$Zip) { return }
    $archive = [IO.Compression.ZipFile]::OpenRead($Zip)
    try {
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName
            if (!$seen.Add($name)) { throw 'Unexpected or duplicate ZIP entry.' }
            if ($name -cin $WayuPackage) {
                $original = Get-Item -LiteralPath (Join-Path $Folder $name)
                if ($entry.Length -ne $original.Length) { throw "ZIP length mismatch for $name." }
                $expected = (Get-FileHash -LiteralPath $original.FullName).Hash
            } else { throw 'Unexpected or duplicate ZIP entry.' }
            $stream = $entry.Open()
            try { $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
            finally { $stream.Dispose() }
            if ($digest -cne $expected) { throw "ZIP content mismatch for $name." }
        }
        if ($seen.Count -ne $WayuPackage.Count) { throw 'The ZIP is incomplete.' }
    } finally { $archive.Dispose() }
}

function New-WayuZip {
    param([Parameter(Mandatory)][string] $Folder, [Parameter(Mandatory)][string] $Zip)
    Assert-WayuPackage -Folder $Folder
    $archive = [IO.Compression.ZipFile]::Open($Zip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $WayuPackage) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $Folder $name), $name, [IO.Compression.CompressionLevel]::SmallestSize)
        }
    } finally { $archive.Dispose() }
    Assert-WayuPackage -Folder $Folder -Zip $Zip
}

function Assert-WayuRuntimeSetup {
    param([Parameter(Mandatory)][string] $Path, [Parameter(Mandatory)][string] $Version)
    $file = Get-Item -LiteralPath $Path
    if ($file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or $file.Name -cne "Wayu-Runtime-Setup.exe" -or $file.Length -le 50MB -or
        $file.VersionInfo.ProductVersion.Trim() -cne $Version -or $file.VersionInfo.FileVersion.Trim() -cne "$Version.0") {
        throw 'Unexpected installer filename or version.'
    }
}
