# Run against isolated screenshots under Windows PowerShell -STA.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore,WindowsBase,PresentationFramework,System.Drawing
$project = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$exe = & (Join-Path $project 'Build.ps1') -PassThru | Select-Object -Last 1
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe))
$fixture = Join-Path $project ('.review-imp-' + [Guid]::NewGuid().ToString('N'))
$working = [string](Join-Path $fixture 'album\working')
$flags = [Reflection.BindingFlags]'Instance,NonPublic'
$dispatcher = [Windows.Threading.Dispatcher]::CurrentDispatcher
[Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Threading.DispatcherSynchronizationContext]::new($dispatcher))
function Assert-Import($condition, $message) {
    if (!$condition) { throw $message }
    Write-Output "PASS $message"
}
function Add-PhotoSample($relative, $color) {
    $p = Join-Path $fixture $relative
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($p)) | Out-Null
    $bmp = [Drawing.Bitmap]::new(128,72)
    $graphics = [Drawing.Graphics]::FromImage($bmp)
    try {
        $graphics.Clear([Drawing.Color]::FromName($color))
        $format = if ($p.EndsWith('.png')) { [Drawing.Imaging.ImageFormat]::Png } else { [Drawing.Imaging.ImageFormat]::Jpeg }
        $bmp.Save($p, $format)
    } finally { $graphics.Dispose(); $bmp.Dispose() }
    return $p
}
function Invoke-SampleImport($location, $device = 'PS5', $manual = '', $allowUnknown = $false, $preview = $null) {
    $request = [ShotBrowser.ImportRequest]::new()
    $request.Paths = [string[]]@($location)
    $request.Platform = [ShotBrowser.ImportPlatform]$device
    $request.ManualGame = $manual
    $request.IncludeUnrecognized = $allowUnknown
    if ($preview) { $request.GetType().GetField('Preview',$flags).SetValue($request,$preview.PSObject.BaseObject) }
    $known = [Collections.Generic.Dictionary[string,string]]::new()
    $native = [Collections.Generic.HashSet[string]]::new()
    $progress = [Progress[string]]::new()
    $arguments = [object[]]@($request,$working,'',$known,$native,$progress,[Threading.CancellationToken]::None)
    $assembly.GetType('ShotBrowser.ImportWorkflow').GetMethod('Copy').Invoke($null,$arguments)
}
function Get-Preview($directory) {
    $resource = $assembly.GetManifestResourceStream('ShotBrowser.ImportDialog.xaml')
    try { $dialog = [Windows.Markup.XamlReader]::Load($resource) } finally { $resource.Dispose() }
    try {
        $controller = $assembly.GetType('ShotBrowser.ImportDialog+Selection')
        $selection = [Activator]::CreateInstance($controller,@($dialog))
        $controller.GetField('paths',$flags).GetValue($selection).Add($directory)
        $controller.GetField('folderSelected',$flags).SetValue($selection,$true)
        $null = $controller.GetMethod('RefreshPaths',$flags).Invoke($selection,@())
        $until = [DateTime]::UtcNow.AddSeconds(15)
        do {
            $null = $dispatcher.Invoke([Action]{},[Windows.Threading.DispatcherPriority]::ApplicationIdle)
            Start-Sleep -Milliseconds 15
        } while (!$dialog.FindName('Confirm').IsEnabled -and [DateTime]::UtcNow -lt $until)
        $groups = $dialog.FindName('PreviewGames')
        $include = $dialog.FindName('IncludeUnrecognized')
        if ($groups.Items.Count -ne 1 -or $groups.Items[0].Count -ne 2 -or $include.IsChecked -or $include.Visibility -ne 'Visible') {
            throw "Wrong default import scope $($dialog.FindName('PreviewSummary').Text)"
        }
        $include.IsChecked = $true
        if ($groups.Items.Count -ne 2) { throw 'Opt-in did not update the per-game preview.' }
        $include.IsChecked = $false
        return $controller.GetField('preview',$flags).GetValue($selection)
    } finally { $dialog.Close() }
}
try {
    $usb = Join-Path $fixture 'usb'
    $first = Add-PhotoSample 'usb\Backup\PS5\CREATE\Screenshots\Demo\Demo_20260610120000123.png' Red
    $photo = Add-PhotoSample 'usb\DCIM\100PHOTO\Family_20260610120000123.jpg' Blue
    $second = Join-Path ([IO.Path]::GetDirectoryName($first)) 'Demo_20260611120000123.png'
    [IO.File]::Copy($first,$second)
    $snapshot = Get-Preview $usb
    Assert-Import ($snapshot.Items.Count -eq 2 -and $snapshot.Unrecognized.Count -eq 1) 'Per-game preview excludes ordinary photographs until selected'
    $late = Add-PhotoSample 'usb\Backup\PS5\CREATE\Screenshots\Demo\Demo_20260910120000123.png' Green
    $result = Invoke-SampleImport $usb PS5 '' $false $snapshot
    $shots = [ShotBrowser.ImportedLibrary]::Read($working)
    Assert-Import ($result.SourcesMoved -eq 2 -and [IO.File]::Exists($photo) -and [IO.File]::Exists($late)) 'Default move uses only confirmed preview files'
    Assert-Import ($shots.Count -eq 2 -and $shots[0].Taken -ne $shots[1].Taken) 'Identical pixels at different times retain both capture events'
    $archive = [ShotBrowser.GalleryArchive]::Archive($working,'',$shots[0].GameId,'Demo','PS5',$shots,'Demo-final',$false)
    $original = [ShotBrowser.GalleryArchive]::Read($working) | Where-Object { [IO.Path]::GetFileName($_.Files[0]) -eq [IO.Path]::GetFileName($first) }
    [IO.File]::Copy($original.Files[0],$first)
    $result = Invoke-SampleImport $first
    Assert-Import ($result.Archived -eq 1 -and $result.Added -eq 0 -and [IO.File]::Exists($first) -and [ShotBrowser.ImportedLibrary]::Read($working).Count -eq 0) 'Archived duplicate retained at source without a new working copy'
    $result = Invoke-SampleImport (Join-Path $usb 'DCIM') PS5 'Manual' $true
    Assert-Import ($result.Added -eq 1 -and ![IO.File]::Exists($photo)) 'Explicit opt-in accepts loose photographs'
    $null = Add-PhotoSample 'deck\userdata\12\760\remote\1234567\screenshots\20261020123000_1.jpg' Blue
    $null = Add-PhotoSample 'deck\userdata\80\760\remote\1234567\screenshots\20261020123000_1.png' Blue
    $null = Add-PhotoSample 'deck\userdata\12\760\remote\1234567\screenshots\20261020123001_1.jpg' Blue
    $null = Add-PhotoSample 'deck\userdata\12\760\remote\1234567\screenshots\20261020123001_1.png' Red
    $null = Add-PhotoSample 'deck\userdata\12\760\remote\1234567\screenshots\20261020123002_1.jpg' Blue
    $null = Add-PhotoSample 'deck\userdata\12\760\remote\1234567\screenshots\20261020123002_1.png' Blue
    $result = Invoke-SampleImport (Join-Path $fixture 'deck') SteamDeck
    $deck = @([ShotBrowser.ImportedLibrary]::Read($working) | Where-Object Platform -eq 'Steam Deck')
    Assert-Import ($result.Added -eq 6 -and $deck.Count -eq 5) 'Deck files keep independent accounts and distinct scenes'
    $paired = @($deck | Where-Object { $_.Files.Count -gt 1 })
    Assert-Import ($paired.Count -eq 1 -and $paired[0].Taken.Second -eq 2) 'Matching same-account JPEG and PNG are paired'
    $flat = Add-PhotoSample 'deck2\2026\20261020123300_1.png' Brown
    $found = [ShotBrowser.ImportSources]::Find([string[]]@($flat),[ShotBrowser.ImportPlatform]::SteamDeck,'1234567',[Threading.CancellationToken]::None,$working)
    Assert-Import ($found.Items[0].GameId -eq '1234567') 'Manual AppID takes priority over plain numeric year folders'
    [IO.File]::SetLastWriteTimeUtc($flat,[DateTime]::UtcNow.AddHours(-1))
    $result = Invoke-SampleImport $flat SteamDeck '1234567' $false $found
    Assert-Import ($result.Failed -eq 1 -and [IO.File]::Exists($flat)) 'Source modified after preview is preserved'
    # Reconstruct the v2 record and its legacy content-only directory key, including
    # a source outside the library to verify deduplication before and after archive.
    $oldSource = Add-PhotoSample 'legacy\Vintage_20260610120000123.jpg' Teal
    $oldItem = [ShotBrowser.ImportSources]::Find([string[]]@($oldSource),[ShotBrowser.ImportPlatform]::PS5,'',[Threading.CancellationToken]::None,$working).Items[0]
    $identity = [Text.Encoding]::UTF8.GetBytes($oldItem.GameId.ToUpperInvariant() + [char]0)
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        $digest = $hash.ComputeHash([byte[]]($identity + [IO.File]::ReadAllBytes($oldSource)))
        $oldId = [BitConverter]::ToString($digest).Replace('-','').ToLowerInvariant()
    } finally { $hash.Dispose() }
    $record = Join-Path $working "PS5\$oldId"
    [IO.Directory]::CreateDirectory($record) | Out-Null
    $leaf = [IO.Path]::GetFileName($oldSource)
    $oldImage = Join-Path $record $leaf
    [IO.File]::Copy($oldSource,$oldImage)
    $writer = [IO.BinaryWriter]::new([IO.File]::Create((Join-Path $record 'capture.info')))
    try {
        $writer.Write([int]2)
        $writer.Write([string]$oldItem.GameId)
        $writer.Write([string]$oldItem.GameName)
        $writer.Write([string]$oldItem.Stem)
        $writer.Write([long]$oldItem.Taken.ToBinary())
        $writer.Write('.jpg')
        $writer.Write([string]$leaf)
    } finally { $writer.Dispose() }
    $result = Invoke-SampleImport $oldSource
    Assert-Import ($result.Duplicates -eq 1 -and $result.SourcesMoved -eq 1) 'Existing v2 working record is recognized and verified'
    [IO.File]::Copy($oldImage,$oldSource)
    $vintage = [Collections.Generic.List[ShotBrowser.Shot]]::new()
    $vintage.Add(([ShotBrowser.ImportedLibrary]::Read($working) | Where-Object GameName -eq 'Vintage'))
    $null = [ShotBrowser.GalleryArchive]::Archive($working,'',$oldItem.GameId,'Vintage','PS5',$vintage,'Vintage-final',$false)
    $result = Invoke-SampleImport $oldSource
    Assert-Import ($result.Archived -eq 1 -and [IO.File]::Exists($oldSource)) 'Archived v2 capture is recognized without removing its source'
} finally {
    $resolved = [IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -eq $project -and [IO.Path]::GetFileName($resolved) -match '^\.review-imp-[a-f0-9]{32}$' -and [IO.Directory]::Exists($resolved)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
