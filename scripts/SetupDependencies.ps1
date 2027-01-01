# Since 0.7.5 Setup downloads missing components only. ZIP contains no runtimes.
# Build-RuntimeSetup.ps1 embeds the same pins. ZipPath describes 0.6.3-0.7.4 archives.
$WayuRuntimes = @(
    [pscustomobject]@{
        Kind = 'Desktop'
        Name = 'desktop.exe'
        ZipPath = 'runtimes/windowsdesktop-runtime-10.0.16-win-x64.exe'
        Url = 'https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-win-x64.exe'
        Hash = 'CB64D47D25E65B95D9A33ACACABC8742BF432DB2CC687E0642765566FC3A3FD3'
    }
    [pscustomobject]@{
        Kind = 'Vc'
        Name = 'vc.exe'
        ZipPath = 'runtimes/VC_redist.x64.exe'
        Url = 'https://download.visualstudio.microsoft.com/download/pr/c5d455ba-0384-409f-a5c4-c8faba4b0205/7ACA0477C32519E54D888102ECF02495C8C05F83D61858A73BF75958DDC29835/VC_redist.x64.exe'
        Hash = '7ACA0477C32519E54D888102ECF02495C8C05F83D61858A73BF75958DDC29835'
    }
)

function Assert-WayuRuntimeSpecs {
    if ($WayuRuntimes.Count -ne 2 -or 'Desktop' -cnotin $WayuRuntimes.Kind -or 'Vc' -cnotin $WayuRuntimes.Kind) {
        throw 'Expected Desktop and Vc runtime specs.'
    }
    foreach ($item in $WayuRuntimes) {
        $uri = [Uri]::new($item.Url, [UriKind]::Absolute)
        $hostName = if ($item.Kind -ceq 'Desktop') { 'builds.dotnet.microsoft.com' } else { 'download.visualstudio.microsoft.com' }
        $path = if ($item.Kind -ceq 'Desktop') {
            '/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-win-x64.exe'
        } else {
            "/download/pr/c5d455ba-0384-409f-a5c4-c8faba4b0205/$($item.Hash)/VC_redist.x64.exe"
        }
        if ($item.Name -cne ($item.Kind.ToLowerInvariant() + '.exe') -or $item.Hash -cnotmatch '\A[A-F0-9]{64}\z' -or
            $uri.Scheme -cne 'https' -or !$uri.IsDefaultPort -or $uri.UserInfo -or $uri.Host -cne $hostName -or
            $item.Url -cnotin @("https://$hostName$path","https://$($hostName):443$path")) {
            throw "Invalid runtime spec for $($item.Kind)."
        }
    }
}

# Unmodified, officially signed SAR release and matching source distribution.
# Runtime code also pins the MSI and verifies the actual installed driver identity.
$WayuSarFiles = @(
    [pscustomobject]@{ Name = 'SynchronousAudioRouter-0.14.0.433-x64.msi'; Path = 'drivers/SynchronousAudioRouter-0.14.0.433-x64.msi';
        Url = 'https://github.com/eiz/SynchronousAudioRouter/releases/download/v0.14.0/SynchronousAudioRouter-0.14.0.433-x64.msi';
        Hash = 'CC3A22C972927CE7C0773118D79EF2E0369B700D12607AEBC77959C552255DE6' }
    [pscustomobject]@{ Name = 'SAR-2a83775-source.zip'; Path = 'drivers/SAR-2a83775-source.zip';
        Url = 'https://codeload.github.com/eiz/SynchronousAudioRouter/zip/2a837756de12af87b48f1dfd38a5c8710b5d372e';
        Hash = 'AD78D800D7645C555FA9063A729F536B34EAD7CD697891CE1EA2B353DEFF2473' }
)
$WayuSarLicenses = @(
    [pscustomobject]@{ Entry = 'COPYING.txt'; Path = 'licenses/SAR-GPL3.txt'; Hash = 'C53A65C2FD561C87EAABF1072EF5DCAB8653042BC15308465F52413585EB6271' }
    [pscustomobject]@{ Entry = 'COPYING-V2.txt'; Path = 'licenses/SAR-GPL2.txt'; Hash = '8177F97513213526DF2CF6184D8FF986C675AFB514D4E68A404010521B880643' }
    [pscustomobject]@{ Entry = 'driver/LICENSE'; Path = 'licenses/SAR-Driver-MIT.txt'; Hash = '7D442EEED1A88A38F6E33B7B9E2AA7CA8EE61BD2B27782C3BC238F14238F4B7F' }
)

function Assert-WayuSarPayload([string] $Folder) {
    foreach ($item in ($WayuSarFiles + $WayuSarLicenses)) {
        $file = Get-Item -LiteralPath (Join-Path $Folder $item.Path)
        if ($file.PSIsContainer -or $file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
            (Get-FileHash -LiteralPath $file.FullName).Hash -cne $item.Hash) { throw "Invalid SAR payload: $($item.Path)." }
    }
}

function Add-WayuSarPayload([string] $Folder, [string] $Cache) {
    foreach ($item in $WayuSarFiles) {
        $path = Get-WayuToolFile $Cache $item.Name $item.Url $item.Hash
        if ($item.Name.EndsWith('.msi')) {
            $sig = Get-AuthenticodeSignature -LiteralPath $path
            if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Thumbprint -cne '9F1D33426A694288900BF529BF55A61F20A6F543') {
                throw 'Invalid original SAR MSI signature.'
            }
        }
        $target = Join-Path $Folder $item.Path
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        Copy-Item -LiteralPath $path -Destination $target
    }
    # Exact upstream notices; the entire corresponding source ZIP is furnished offline.
    $archive = [IO.Compression.ZipFile]::OpenRead((Join-Path $Folder $WayuSarFiles[1].Path))
    try {
        foreach ($item in $WayuSarLicenses) {
            $entry = $archive.GetEntry('SynchronousAudioRouter-2a837756de12af87b48f1dfd38a5c8710b5d372e/' + $item.Entry)
            if ($null -eq $entry) { throw 'Missing upstream SAR license.' }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $Folder $item.Path), $true)
        }
    } finally { $archive.Dispose() }
    Assert-WayuSarPayload $Folder
}

function Get-WayuSetupCache([string] $Artifacts) {
    $cache = if ($env:WAYU_SETUP_CACHE) { [IO.Path]::GetFullPath($env:WAYU_SETUP_CACHE) } else { Join-Path $Artifacts 'setup-cache' }
    $folder = [IO.Directory]::CreateDirectory($cache)
    if ($folder.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected cache link.' }
    return $folder.FullName
}

function Get-WayuToolFile([string] $Cache, [string] $Name, [string] $Url, [string] $Digest) {
    $path = Join-Path $Cache $Name
    if (!(Test-Path -LiteralPath $path)) {
        $temp = Join-Path $Cache ([Guid]::NewGuid().ToString('N') + '.tmp')
        try {
            Invoke-WebRequest -Uri $Url -OutFile $temp -TimeoutSec 240 -ErrorAction Stop
            if ((Get-FileHash -LiteralPath $temp).Hash -cne $Digest) { throw "Bad download for $Name." }
            [IO.File]::Move($temp, $path)
        } finally {
            if (Test-Path -LiteralPath $temp -PathType Leaf) { Remove-Item -LiteralPath $temp }
        }
    }
    $file = Get-Item -LiteralPath $path -Force
    if ($file.PSIsContainer -or $file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        (Get-FileHash -LiteralPath $path).Hash -cne $Digest) { throw "Bad dependency $Name." }
    return $path
}

function Get-WayuRuntimeFiles([string] $Cache) {
    $paths = @{}
    foreach ($item in $WayuRuntimes) {
        $path = Get-WayuToolFile $Cache $item.Name $item.Url $item.Hash
        $sig = Get-AuthenticodeSignature -LiteralPath $path
        if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch '(^|, )O=Microsoft Corporation(,|$)') {
            throw "Invalid Microsoft signature for $($item.Kind)."
        }
        $paths[$item.Kind] = $path
    }
    return $paths
}

function Get-WayuCompiler([string] $Cache, [string] $Build) {
    $tools = Get-WayuToolFile $cache 'inno.nupkg' 'https://api.nuget.org/v3-flatcontainer/tools.innosetup/6.7.3/tools.innosetup.6.7.3.nupkg' 'F780898E402FF80612CC8D9FCB8C6E02932BD1CB4C900FFDAA31F9341CFB49F4'
    $language = Get-WayuToolFile $cache 'ChineseSimplified.isl' 'https://raw.githubusercontent.com/jrsoftware/issrc/is-6_7_3/Files/Languages/Unofficial/ChineseSimplified.isl' '7D544B9BB1D142CFA11F2E5D3CC8ABE2E55F8E066C5124E3772675AA236E1278'
    $toolDir = Join-Path $build 'compiler'
    [IO.Compression.ZipFile]::ExtractToDirectory($tools, $toolDir)
    $compiler = Join-Path $toolDir 'tools\ISCC.exe'
    foreach ($name in 'ISCC.exe','ISCmplr.dll','ISPP.dll') {
        $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $toolDir 'tools' $name)
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|, )O=Pyrsys B\.V\.(,|$)') {
            throw "Inno Setup signature check failed for $name."
        }
    }
    return @{ Compiler = $compiler; Language = $language }
}
