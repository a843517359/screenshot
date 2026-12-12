# Isolated stale-scan, interrupted archive and index diagnostics regression checks.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName WindowsBase,PresentationCore,PresentationFramework,System.Drawing
$project = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$exe = & (Join-Path $project 'Build.ps1') -PassThru | Select-Object -Last 1
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe))
$fixture = Join-Path $project ('.qa-archive-safety-' + [Guid]::NewGuid().ToString('N'))
$steam = Join-Path $fixture 'steam'
$working = Join-Path $fixture 'albums\整理中'
$completed = [ShotBrowser.GalleryArchive]::CompletedRoot($working)
$game = Join-Path $steam 'userdata\7\760\remote\42'
$screens = Join-Path $game 'screenshots'
$target = Join-Path $completed 'test-album'
$shots = [Collections.Generic.List[ShotBrowser.Shot]]::new()

function Assert-ArchiveCheck($condition, $message) {
    if (!$condition) { throw $message }
    Write-Output "PASS $message"
}
function Write-TestImage($path, $color = 'Black') {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
    $bitmap = [Drawing.Bitmap]::new(10, 10)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.Clear([Drawing.Color]::FromName($color))
        $format = if ($path.EndsWith('.png')) { [Drawing.Imaging.ImageFormat]::Png } else { [Drawing.Imaging.ImageFormat]::Jpeg }
        $bitmap.Save($path, $format)
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
}
function Invoke-TestArchive {
    [ShotBrowser.GalleryArchive]::Archive($working, $steam, '42', 'test', 'Steam', $shots, 'test-album', $true)
}
function Expect-StaleScan {
    $failure = ''
    try { Invoke-TestArchive | Out-Null } catch { $failure = $_.Exception.GetBaseException().Message }
    Assert-ArchiveCheck ($failure.Contains('刷新图库') -and ![IO.Directory]::Exists($target) -and
        [IO.File]::Exists($shots[0].Files[0])) 'Stale scan aborts before any files move or an album is created'
}

try {
    foreach ($stem in '20261212105344_1','20261212105345_1') {
        $shot = [ShotBrowser.Shot]::new()
        $shot.GameId = '42'
        $shot.GameName = 'test'
        $shot.Key = "7|42/$stem"
        $image = Join-Path $screens "$stem.jpg"
        Write-TestImage $image
        $shot.Files.Add($image)
        $shots.Add($shot)
    }
    $first = $shots[0].Files[0]
    $second = $shots[1].Files[0]
    $external = Join-Path $fixture 'external\42_20261212105344_1.png'
    $shots[0].Files.Add($external)
    Write-TestImage $external
    $firstHash = (Get-FileHash -LiteralPath $first).Hash
    $held = Join-Path $fixture 'held.jpg'
    [IO.File]::Move($second,$held)
    Expect-StaleScan
    [IO.File]::Move($held,$second)
    [IO.File]::Move($external,$held)
    Expect-StaleScan
    [IO.File]::Move($held,$external)
    $actual = Invoke-TestArchive
    Assert-ArchiveCheck ($actual -eq $target -and [ShotBrowser.GalleryArchive]::Read($working).Count -eq 2) 'Fresh scan archives both pictures'

    # Reproduce the old format left after the Steam directory move and a failed final check.
    $index = Join-Path $target '.shotbrowser-album.xml'
    $pending = Join-Path $target '.shotbrowser-album-pending.xml'
    [xml]$manifest = [IO.File]::ReadAllText($index)
    [IO.File]::Move($index,$pending)
    $relative = Join-Path 'screenshots' ([IO.Path]::GetFileName($second))
    [IO.File]::Move((Join-Path $target $relative),$held)
    $receipt = Join-Path $target ('.shotbrowser-progress-' + $manifest.album.id)
    [IO.File]::WriteAllText($receipt,"0" + [char]10 + "1" + [char]10)
    Write-TestImage $second
    $script:missingPaths = @()
    $decline = { param($missing) $script:missingPaths = $missing; return $false }
    $cancelled = $false
    try { [ShotBrowser.GalleryArchive]::ResumePending($working,$steam,$target,$decline) | Out-Null }
    catch { $cancelled = $_.Exception.GetBaseException() -is [OperationCanceledException] }
    Assert-ArchiveCheck ($cancelled -and [IO.File]::Exists($pending) -and $script:missingPaths.Count -eq 1 -and
        $script:missingPaths[0] -eq $relative) 'Cancellation keeps the old transaction and lists the exact missing image'
    $accept = { param($missing) return $missing.Count -eq 1 }
    [ShotBrowser.GalleryArchive]::ResumePending($working,$steam,$target,$accept) | Out-Null
    $archived = [ShotBrowser.GalleryArchive]::Read($working)
    Assert-ArchiveCheck ($archived.Count -eq 1 -and [IO.File]::Exists($index) -and ![IO.File]::Exists($pending) -and
        [IO.File]::Exists($second) -and (Get-FileHash -LiteralPath $archived[0].Files[0]).Hash -eq $firstHash) 'Explicit skip keeps archived files and the later Steam session intact'

    $warnings = [Collections.Generic.List[string]]::new()
    [IO.File]::WriteAllText($index,'<broken')
    $null = [ShotBrowser.GalleryArchive]::Read($working,$warnings)
    Assert-ArchiveCheck ($warnings.Count -eq 1 -and $warnings[0].Contains($target) -and [IO.File]::Exists($archived[0].Files[0])) 'Malformed manifest reports the affected folder and leaves images accessible'
    [IO.File]::Move($index,(Join-Path $fixture 'bad-index.xml'))
    $warnings.Clear()
    $null = [ShotBrowser.GalleryArchive]::Read($working,$warnings)
    Assert-ArchiveCheck ($warnings.Count -eq 1 -and $warnings[0].Contains($target)) 'Missing manifest reports the affected folder'

    $deck = Join-Path $completed 'old-deck'
    $jpg = Join-Path $deck 'Steam Deck\aaa\capture.jpg'
    $png = Join-Path $deck 'Steam Deck\bbb\capture.png'
    Write-TestImage $jpg 'Red'
    Write-TestImage $png 'Blue'
    $deckXml = @'
<album version="1" id="00000000000000000000000000000001" game="42" name="test" platform="Steam Deck">
  <move kind="record" source="C:\old\aaa" to="Steam Deck\aaa" />
  <move kind="record" source="C:\old\bbb" to="Steam Deck\bbb" />
  <shot key="import|steam|42|20261212103030_1" date="0">
    <file>Steam Deck\aaa\capture.jpg</file>
    <file>Steam Deck\bbb\capture.png</file>
  </shot>
</album>
'@
    [IO.File]::WriteAllText((Join-Path $deck '.shotbrowser-album.xml'),$deckXml)
    $rows = [ShotBrowser.GalleryArchive]::Read($working)
    Assert-ArchiveCheck ($rows.Count -eq 2 -and $rows[0].Key -ne $rows[1].Key -and $rows[0].Files.Count -eq 1 -and
        $rows[1].Files.Count -eq 1) 'Unrelated pictures historically paired by timestamp are separately browsable'
    $filesMethod = [ShotBrowser.GalleryArchive].GetMethod('ImportedFiles',[Reflection.BindingFlags]'Static,NonPublic')
    $paths = @($filesMethod.Invoke($null,@([string]$working,'Steam Deck')))
    Assert-ArchiveCheck ($paths.Count -eq 2 -and $paths -contains $jpg -and $paths -contains $png) 'The archive deduplication lookup includes both original file paths'
    Write-TestImage $png 'Red'
    $rows = [ShotBrowser.GalleryArchive]::Read($working)
    Assert-ArchiveCheck ($rows.Count -eq 1 -and $rows[0].Files.Count -eq 2) 'Matching archival Deck variants stay grouped'

    $stream = $assembly.GetManifestResourceStream('ShotBrowser.ArchiveDialog.xaml')
    try { $dialog = [Windows.Markup.XamlReader]::Load($stream) } finally { $stream.Dispose() }
    $promptType = $assembly.GetType('ShotBrowser.ArchiveDialog+Prompt', $true)
    $null = [Activator]::CreateInstance($promptType,@($dialog,'album','test','Steam+Steam Deck',3,$completed,$false,2))
    $externalCheck = $dialog.FindName('External')
    $hint = $dialog.FindName('ExternalHint')
    Assert-ArchiveCheck (!$externalCheck.IsChecked -and $externalCheck.Content.Contains('2') -and $hint.Text.Contains('整理中')) 'Default scope identifies how many external files stay in the working view'
    $externalCheck.IsChecked = $true
    Assert-ArchiveCheck ($hint.Text.Contains('移入归档')) 'Moving external files updates the scope description'
    $dialog.FindName('DeckOption').IsChecked = $true
    Assert-ArchiveCheck ($hint.Visibility -eq 'Collapsed' -and $externalCheck.Visibility -eq 'Collapsed') 'Deck scope hides the Steam-only option'
    $dialog.Close()
} finally {
    $path = [IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($path) -eq $project -and
        [IO.Path]::GetFileName($path) -match '^\.qa-archive-safety-[a-f0-9]{32}$' -and [IO.Directory]::Exists($path)) {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
