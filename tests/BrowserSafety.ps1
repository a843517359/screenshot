# Windows PowerShell -STA. -TestRecycle exercises the real shell with generated files only.
param([switch]$TestRecycle)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName WindowsBase,PresentationCore,PresentationFramework,System.Drawing
$project = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$exe = & (Join-Path $project 'Build.ps1') -PassThru | Select-Object -Last 1
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe))
$type = $assembly.GetType('ShotBrowser.GalleryWindow')
$flags = [Reflection.BindingFlags]'Instance,NonPublic'
$dispatcher = [Windows.Threading.Dispatcher]::CurrentDispatcher
[Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Threading.DispatcherSynchronizationContext]::new($dispatcher))
$fixture = Join-Path $project ('.viewer-' + [Guid]::NewGuid().ToString('N'))
$steam = Join-Path $fixture 'steam'
$external = Join-Path $fixture 'png'
$managed = Join-Path $fixture 'working'
$window = $null

function New-TestImage($path, $color) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
    $bitmap = [Drawing.Bitmap]::new(256,144)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.Clear([Drawing.Color]::FromName($color))
        $format = if ($path.EndsWith('.png')) { [Drawing.Imaging.ImageFormat]::Png } else { [Drawing.Imaging.ImageFormat]::Jpeg }
        $bitmap.Save($path, $format)
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
}
function Wait-Viewer([scriptblock]$check) {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        $dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::ApplicationIdle)
        if (& $check) { return }
        Start-Sleep -Milliseconds 10
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out: $($window.FindName('StatusText').Text)"
}
function Assert-Viewer($ok, $message) {
    if (!$ok) { throw "$message - $($window.FindName('StatusText').Text)" }
    Write-Output "PASS $message"
}
function Invoke-ViewerAction($method) {
    $operation = $type.GetMethod($method,$flags).Invoke($gallery,@())
    if ($operation) {
        Wait-Viewer { $operation.IsCompleted }
        $operation.GetAwaiter().GetResult() | Out-Null
    }
}
try {
    $screens = Join-Path $steam 'userdata\10\760\remote\7821470\screenshots'
    $jpg = Join-Path $screens '20260110090100_1.jpg'
    $thumb = Join-Path $screens 'thumbnails\20260110090100_1.jpg'
    $png = Join-Path $external '7821470_20260110090100_1.png'
    New-TestImage $jpg 'SteelBlue'
    New-TestImage $thumb 'Blue'
    New-TestImage $png 'SteelBlue'
    New-TestImage (Join-Path $screens '20260110100100_1.jpg') 'Red'
    New-TestImage (Join-Path $steam 'userdata\10\760\remote\7821471\screenshots\20260110050100_1.jpg') 'White'
    $apps = [IO.Directory]::CreateDirectory((Join-Path $steam 'steamapps'))
    [IO.File]::WriteAllText((Join-Path $apps.FullName 'appmanifest_7821470.acf'), '"appid" "7821470" "name" "Sky Hill" "installdir" "sky"')
    $gallery = [Activator]::CreateInstance($type,$flags,$null,@([string]$managed),$null)
    $window = $gallery.View
    $type.GetField('folder',$flags).SetValue($gallery,[string]$steam)
    $type.GetField('extraFolder',$flags).SetValue($gallery,[string]$external)
    $film = $window.FindName('Filmstrip')
    $games = $window.FindName('GameList')
    $delete = $window.FindName('DeleteBtn')
    $search = $window.FindName('SearchBox')
    $window.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.FrameworkElement]::LoadedEvent))
    Wait-Viewer { $delete.IsEnabled }
    if ($type.GetField('steamRoot',$flags).GetValue($gallery) -ne $steam) { throw 'Incorrect fixture root' }
    $search.Text = 'HILL'
    Assert-Viewer ($games.Items.Count -eq 2 -and $film.Items.Count -eq 2) 'Search by game title filters the gallery'
    $search.Text = '7821470'
    Assert-Viewer ($games.Items.Count -eq 2 -and $games.Items[1].Name -eq 'Sky Hill') 'Search by AppID'
    $search.Clear()
    $row = @($games.Items | Where-Object { $_.Id -eq '7821470' })[0]
    $games.SelectedItem = $row
    Wait-Viewer { $delete.IsEnabled }
    $film.SelectedIndex = 1
    Assert-Viewer (!$delete.IsEnabled) 'Delete disabled immediately on navigation'
    $blocked = $type.GetMethod('DeleteCurrent',$flags).Invoke($gallery,@())
    Assert-Viewer ($blocked.IsCompleted -and [IO.File]::Exists($jpg) -and [IO.File]::Exists($png)) 'Delete shortcut rejected during loading'
    Wait-Viewer { $delete.IsEnabled }
    $selected = $film.SelectedItem.Shot.Key
    $games.SelectedIndex = 0
    Wait-Viewer { $delete.IsEnabled }
    $games.SelectedItem = $row
    Wait-Viewer { $delete.IsEnabled }
    Assert-Viewer ($film.SelectedItem.Shot.Key -eq $selected) 'Game selection restores last viewed shot'
    Invoke-ViewerAction 'ToggleFullScreen'
    Assert-Viewer ($window.WindowStyle -eq 'None' -and $window.FindName('Rail').Visibility -eq 'Collapsed') 'Full screen hides sidebar'
    Invoke-ViewerAction 'ToggleZoom'
    Invoke-ViewerAction 'SwitchVersion'
    Assert-Viewer ($type.GetField('displayedPath',$flags).GetValue($gallery) -eq $jpg) 'Switching version displays the paired JPEG'
    Assert-Viewer ($type.GetField('zoomed',$flags).GetValue($gallery)) 'Switching versions preserves 1:1 zoom'
    Invoke-ViewerAction 'ToggleFullScreen'
    Assert-Viewer ($window.WindowStyle -eq 'SingleBorderWindow' -and $film.Visibility -eq 'Visible') 'Exiting full screen restores controls'
    if ($TestRecycle) {
        foreach ($p in @($jpg,$png,$thumb)) {
            if (![IO.Path]::GetFullPath($p).StartsWith($fixture + '\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid test file' }
        }
        $paths = @($film.SelectedItem.Shot.Files) + @($film.SelectedItem.Shot.Thumbnail)
        if ($paths.Count -ne 3 -or @($paths | Where-Object { $_ -notin @($jpg,$png,$thumb) }).Count) { throw 'Unexpected selection' }
        $hashes = @($paths | ForEach-Object { (Get-FileHash -LiteralPath $_).Hash })
        Invoke-ViewerAction 'DeleteCurrent'
        Assert-Viewer ($window.FindName('UndoBtn').IsEnabled -and ![IO.File]::Exists($jpg) -and ![IO.File]::Exists($png) -and ![IO.File]::Exists($thumb)) 'Recycle linked pair and thumbnail as one action'
        [IO.File]::WriteAllText($jpg,'conflict')
        Invoke-ViewerAction 'UndoDelete'
        Assert-Viewer ([IO.File]::ReadAllText($jpg) -eq 'conflict' -and ![IO.File]::Exists($png)) 'Restore refuses to overwrite a new file'
        [IO.File]::Move($jpg, (Join-Path $fixture 'conflict'))
        Invoke-ViewerAction 'UndoDelete'
        Wait-Viewer { $delete.IsEnabled }
        $current = @($paths | ForEach-Object { (Get-FileHash -LiteralPath $_).Hash })
        Assert-Viewer (($current -join ',') -eq ($hashes -join ',') -and $film.SelectedItem.Shot.Key -eq $selected) 'Undo restores exact files and selection'
    }
    $broken = Join-Path $screens '20260111200100_1.jpg'
    [IO.File]::WriteAllText($broken,'unreadable image')
    $window.FindName('RefreshBtn').RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Button]::ClickEvent))
    Wait-Viewer { $film.Items.Count -eq 3 -and $window.FindName('RefreshBtn').IsEnabled }
    $film.SelectedIndex = 0
    Wait-Viewer { $window.FindName('OpenBtn').IsEnabled }
    Assert-Viewer (!$delete.IsEnabled -and !$window.FindName('MainPhoto').Source) 'Undecodable files cannot be accidentally deleted'
} finally {
    if ($window) { $window.Close() }
    $resolved = [IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -eq $project -and [IO.Path]::GetFileName($resolved) -match '^\.viewer-[0-9a-f]{32}$' -and [IO.Directory]::Exists($resolved)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
