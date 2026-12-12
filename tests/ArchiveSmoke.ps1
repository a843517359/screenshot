# Isolated archive regression test. Run with Windows PowerShell -STA.
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run with powershell.exe -STA.' }
Add-Type -AssemblyName WindowsBase,PresentationCore,PresentationFramework,System.Drawing
$project = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$exe = & (Join-Path $project 'Build.ps1') -PassThru | Select-Object -Last 1
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe))
$type = $assembly.GetType('ShotBrowser.GalleryWindow', $true)
$flags = [Reflection.BindingFlags]'Instance,NonPublic'
$dispatcher = [Windows.Threading.Dispatcher]::CurrentDispatcher
[Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Threading.DispatcherSynchronizationContext]::new($dispatcher))
$fixture = Join-Path $project ('.qa-' + [Guid]::NewGuid().ToString('N'))
$steam = Join-Path $fixture 'steam'
$external = Join-Path $fixture 'png'
$managed = Join-Path $fixture 'albums\整理中'
$legacy = Join-Path $fixture 'old-imports'
$completed = [ShotBrowser.GalleryArchive]::CompletedRoot($managed)
$window = $null

function Write-Note($path, $contents) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
    [IO.File]::WriteAllText($path, $contents)
}
function Write-Photo($path, $color) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
    $bitmap = [Drawing.Bitmap]::new(96, 54)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.Clear([Drawing.Color]::FromName($color))
        $format = if ($path.EndsWith('.png')) { [Drawing.Imaging.ImageFormat]::Png } else { [Drawing.Imaging.ImageFormat]::Jpeg }
        $bitmap.Save($path, $format)
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
}
function Wait-For([scriptblock]$check) {
    $until = [DateTime]::UtcNow.AddSeconds(35)
    do {
        $dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::ApplicationIdle)
        if (& $check) { return }
        Start-Sleep -Milliseconds 15
    } while ([DateTime]::UtcNow -lt $until)
    throw "UI timeout: $($window.FindName('StatusText').Text)"
}
function Check($ok, $description) {
    if (!$ok) { throw "$description - $($window.FindName('StatusText').Text)" }
    Write-Output "PASS $description"
}
function Close-Browser {
    if ($script:window) { $script:window.Close(); $script:window = $null }
}
function Open-Browser($path) {
    Close-Browser
    $script:gallery = [Activator]::CreateInstance($type,$flags,$null,@([string]$path),$null)
    $script:window = $gallery.View
    $type.GetField('folder',$flags).SetValue($gallery,[string]$steam)
    $type.GetField('extraFolder',$flags).SetValue($gallery,[string]$external)
    $window.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.FrameworkElement]::LoadedEvent))
    Wait-For { $window.FindName('GameList').Items.Count -gt 0 -and $window.FindName('RefreshBtn').IsEnabled }
    if ($type.GetField('steamRoot',$flags).GetValue($gallery) -ne $steam) { throw 'Fixture Steam root was not selected.' }
}
function Select-Mode([int]$index) {
    $window.FindName('ArchiveMode').SelectedIndex = $index
    Wait-For { $window.FindName('RefreshBtn').IsEnabled -and !$type.GetField('scanning',$flags).GetValue($gallery) }
}
function Select-Platform($tag) {
    $control = $window.FindName('PlatformList')
    $control.SelectedItem = @($control.Items | Where-Object { $_.Tag -eq $tag })[0]
}
function Select-Game($name) {
    $control = $window.FindName('GameList')
    $row = @($control.Items | Where-Object { $_.Name -ceq $name })
    if ($row.Count -ne 1) { throw "Missing or ambiguous game: $name; visible: $($control.Items.Name -join ', ')" }
    $control.SelectedItem = $row[0]
}
function Invoke-Action($method, $argument) {
    $task = $type.GetMethod($method,$flags).Invoke($gallery,@($argument))
    Wait-For { $task.IsCompleted }
    $task.GetAwaiter().GetResult() | Out-Null
}
function Import-PS5([string[]]$paths, $move = $null) {
    $request = [ShotBrowser.ImportRequest]::new()
    $request.Platform = [ShotBrowser.ImportPlatform]::PS5
    $request.Paths = $paths
    if ($null -ne $move) { $request.MoveSources = $move }
    Invoke-Action 'ImportSelected' $request
}
function Apply-Archive($platform, $name, [bool]$includeExternal = $false) {
    if (!$window.FindName('ArchiveBtn').IsEnabled) { throw "Archive command disabled for $name." }
    $choice = [ShotBrowser.ArchiveChoice]::new()
    $choice.Platform = $platform
    $choice.DirectoryName = $name
    $choice.IncludeExternal = $includeExternal
    Invoke-Action 'ApplyArchive' $choice
}
function Has-Photo($label, $folder) {
    $film = $window.FindName('Filmstrip')
    if ($film.Items.Count -ne 1) { throw "Unexpected capture count for $label" }
    if (!($film.SelectedItem.Shot.Files[0].StartsWith($folder + '\', [StringComparison]::OrdinalIgnoreCase))) { throw "Incorrect preview location for $label" }
    Wait-For { $null -ne $window.FindName('MainPhoto').Source }
    Check ($window.FindName('MainPhoto').Source.PixelWidth -eq 96) $label
}

try {
    $a = '4222700011'; $b = '4222700012'
    $stamp = '20261020123010_1'
    $gameA = Join-Path $steam "userdata\300\760\remote\$a"
    $gameB = Join-Path $steam "userdata\300\760\remote\$b"
    Write-Photo (Join-Path $gameA "screenshots\$stamp.jpg") 'SeaGreen'
    Write-Photo (Join-Path $gameA "screenshots\thumbnails\$stamp.jpg") 'DarkGreen'
    Write-Photo (Join-Path $gameB "screenshots\$stamp.jpg") 'Gold'
    $externalA = Join-Path $external ("${a}_$stamp.png")
    $externalB = Join-Path $external ("${b}_$stamp.png")
    Write-Photo $externalA 'PaleGreen'
    Write-Photo $externalB 'Orange'
    $originalPngHash = (Get-FileHash -LiteralPath $externalA).Hash
    Write-Note (Join-Path $gameA 'extra\capture-notes.txt') 'retain all files'
    $install = Join-Path $steam 'steamapps\common\FixtureA\game.dat'
    Write-Note $install 'game installation marker'
    $manifestA = Join-Path $steam "steamapps\appmanifest_$a.acf"
    Write-Note $manifestA ('"appid" "' + $a + '" "name" "Fixture A" "installdir" "FixtureA"')
    Write-Note (Join-Path $steam "steamapps\appmanifest_$b.acf") ('"appid" "' + $b + '" "name" "Fixture B" "installdir" "FixtureB"')
    $nativeB = Join-Path $gameB "screenshots\$stamp.jpg"
    $neighborHash = (Get-FileHash -LiteralPath $nativeB).Hash
    $usb = Join-Path $fixture 'usb\PS5\CREATE\Screenshots'
    $psA = Join-Path $usb 'Climb\Climb_20261021140123123.jpg'
    $psB = Join-Path $usb 'Journey\JoUrNeY_20261021150755123.JpEg'
    Write-Photo $psA 'Salmon'; Write-Photo $psB 'Navy'
    $sourceHash = (Get-FileHash -LiteralPath $psA).Hash

    Open-Browser $legacy
    Import-PS5 @($psA) $false
    $oldShot = $window.FindName('Filmstrip').SelectedItem.Shot
    $oldCopy = $oldShot.Files[0]
    Check ($oldCopy.StartsWith($legacy + '\') -and [IO.File]::Exists($psA)) 'Legacy import preserves source'
    Close-Browser
    # The released v1 format had no original-filename field and used capture.jpg.
    $recordDir = [IO.Path]::GetDirectoryName($oldCopy)
    $v1Image = Join-Path $recordDir 'capture.jpg'
    if ($oldCopy -ne $v1Image) { [IO.File]::Move($oldCopy, $v1Image) }
    $oldCopy = $v1Image
    $writer = [IO.BinaryWriter]::new([IO.File]::Create((Join-Path $recordDir 'capture.info')), [Text.Encoding]::UTF8)
    try {
        $writer.Write([int]1)
        $writer.Write([string]$oldShot.GameId)
        $writer.Write([string]$oldShot.GameName)
        $writer.Write([IO.Path]::GetFileNameWithoutExtension($psA))
        $writer.Write([long]$oldShot.Taken.ToBinary())
        $writer.Write('.jpg')
    } finally { $writer.Dispose() }
    $moved = [ShotBrowser.AlbumTransfer]::MigrateImports($legacy,$managed)
    $second = [ShotBrowser.AlbumTransfer]::MigrateImports($legacy,$managed)
    if ($moved -ne 1 -or $second -ne 0 -or [IO.File]::Exists($oldCopy)) { throw 'Legacy record migration was not idempotent' }
    Open-Browser $managed
    Select-Platform 'PS5'; Select-Game 'Climb'
    Has-Photo 'Migrated record loads from working library' $managed
    $resource = $assembly.GetManifestResourceStream('ShotBrowser.ImportDialog.xaml')
    try { $importDialog = [Windows.Markup.XamlReader]::Load($resource) } finally { $resource.Dispose() }
    Check ($importDialog.FindName('MoveSources').IsChecked -and [ShotBrowser.ImportRequest]::new().MoveSources) 'Import UI and request both default to moving source'
    $importDialog.Close()
    Import-PS5 @($psB)
    Check (![IO.File]::Exists($psB) -and [IO.File]::Exists($psA)) 'Default import moves source while explicit copy preserves original'
    Select-Game 'Journey'
    $v2Name = [IO.Path]::GetFileName($psB)
    $v2Working = $window.FindName('Filmstrip').SelectedItem.Shot.Files[0]
    Check ((Get-Item -LiteralPath $v2Working).Name -ceq $v2Name) 'Working v2 record preserves mixed-case original JPEG filename'

    Select-Platform 'Steam'; Select-Game 'Fixture A'
    Apply-Archive 'Steam' 'A-edited' $true
    $first = Join-Path $completed 'A-edited'
    Check (![IO.Directory]::Exists($gameA) -and [IO.File]::Exists((Join-Path $first "screenshots\$stamp.jpg")) -and
        [IO.File]::Exists((Join-Path $first "screenshots\thumbnails\$stamp.jpg")) -and
        [IO.File]::ReadAllText((Join-Path $first 'extra\capture-notes.txt')) -eq 'retain all files') 'Whole Steam screenshot directory physically moved'
    $movedPng = @(Get-ChildItem -LiteralPath $first -File -Recurse | Where-Object { $_.Name -ceq [IO.Path]::GetFileName($externalA) })
    Check (![IO.File]::Exists($externalA) -and $movedPng.Count -eq 1 -and (Get-FileHash -LiteralPath $movedPng[0].FullName).Hash -eq $originalPngHash) 'Matched external PNG moved byte-for-byte'
    Check ((Get-FileHash -LiteralPath $nativeB).Hash -eq $neighborHash -and [IO.File]::Exists($externalB) -and
        [IO.File]::ReadAllText($install) -eq 'game installation marker' -and [IO.File]::Exists($manifestA)) 'Neighboring game and installation unchanged'
    Select-Game 'Fixture B'
    $blockedFolder = Join-Path $completed 'B-kept-png'
    $pendingFile = Join-Path $blockedFolder '.shotbrowser-album-pending.xml'
    $lock = [IO.File]::Open($nativeB, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        Apply-Archive 'Steam' 'B-kept-png' $false
        Check ([IO.File]::Exists($pendingFile) -and [IO.File]::Exists($nativeB)) 'Exclusive file lock leaves a resumable transaction'
    } finally { $lock.Dispose() }
    Open-Browser $managed
    Select-Mode 1
    $gameList = $window.FindName('GameList')
    $pendingRows = @($gameList.Items | Where-Object { $_.Pending -and $_.Id -eq $blockedFolder })
    Check ($pendingRows.Count -eq 1 -and $pendingRows[0].Count -eq 0) 'Restart lists the interrupted archive before any image arrived'
    $gameList.SelectedItem = $pendingRows[0]
    $archiveButton = $window.FindName('ArchiveBtn')
    Check ($archiveButton.IsEnabled -and $window.FindName('ArchiveLabel').Text -eq '继续归档' -and
        $window.FindName('Filmstrip').Items.Count -eq 0) 'Continue button is actionable with zero photos'
    $archiveButton.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Button]::ClickEvent))
    Wait-For { !$type.GetField('archiving',$flags).GetValue($gallery) -and $window.FindName('RefreshBtn').IsEnabled }
    $recoveredImage = Join-Path $blockedFolder "screenshots\$stamp.jpg"
    Check (![IO.File]::Exists($pendingFile) -and (Get-FileHash -LiteralPath $recoveredImage).Hash -eq $neighborHash -and
        !$gameList.SelectedItem.Pending -and $gameList.SelectedItem.Id -eq $blockedFolder -and
        $archiveButton.IsEnabled -and $window.FindName('ArchiveLabel').Text -eq '重命名目录') 'Continue button finishes move and restores the rename action'
    Check (![IO.Directory]::Exists($gameB) -and [IO.File]::Exists($externalB)) 'External PNG stays at source by default'
    Select-Mode 1; Select-Game 'A-edited'
    Has-Photo 'Completed view displays archived game' $first
    Apply-Archive 'Steam' 'A-renamed'
    $renamed = Join-Path $completed 'A-renamed'
    Check (![IO.Directory]::Exists($first) -and [IO.Directory]::Exists($renamed) -and
        $window.FindName('GameList').SelectedItem.Name -ceq 'A-renamed') 'Rename updates physical folder and UI selection'

    Select-Mode 0; Select-Platform 'PS5'; Select-Game 'Climb'
    $workingCopy = $window.FindName('Filmstrip').SelectedItem.Shot.Files[0]
    Apply-Archive 'PS5' 'Climb-final'
    Check (![IO.File]::Exists($workingCopy) -and [IO.File]::Exists($psA)) 'PS5 archive moves only managed copy'
    Select-Game 'Journey'
    Has-Photo 'Other PS5 game stays in working library' $managed
    Open-Browser $managed
    Select-Mode 1
    Check ($window.FindName('Filmstrip').Items.Count -eq 3 -and !$window.FindName('ReplaceBtn').IsEnabled) 'Restart restores all three completed games'
    Select-Game 'A-renamed'; Has-Photo 'Restart restores renamed Steam game' $renamed
    Select-Platform 'PS5'; Select-Game 'Climb-final'
    Has-Photo 'Restart restores PS5 game' (Join-Path $completed 'Climb-final')
    Check ((Get-FileHash -LiteralPath $window.FindName('Filmstrip').SelectedItem.Shot.Files[0]).Hash -eq $sourceHash) 'PS5 archive byte-identical to original'
    Select-Mode 0; Select-Game 'Journey'
    Apply-Archive 'PS5' 'Journey-final'
    Select-Mode 1; Select-Game 'Journey-final'
    $v2Archive = $window.FindName('Filmstrip').SelectedItem.Shot.Files[0]
    Check (![IO.File]::Exists($v2Working) -and (Get-Item -LiteralPath $v2Archive).Name -ceq $v2Name) 'Archived v2 record preserves the same basename and extension'
} finally {
    Close-Browser
    $resolved = [IO.Path]::GetFullPath($fixture)
    if (([IO.Path]::GetDirectoryName($resolved) -eq $project) -and
        ([IO.Path]::GetFileName($resolved) -match '^\.qa-[0-9a-f]{32}$') -and [IO.Directory]::Exists($resolved)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
