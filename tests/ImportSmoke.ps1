# Run under Windows PowerShell -STA.
param([switch]$TestRecycle)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName WindowsBase,PresentationCore,PresentationFramework,System.Drawing
$exe = & (Join-Path $PSScriptRoot '..\Build.ps1') -PassThru | Select-Object -Last 1
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe))
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('sb-' + [Guid]::NewGuid().ToString('N').Substring(0,10))
$managed = Join-Path $fixture 'managed'
$steam = Join-Path $fixture 'steam'
$flags = [Reflection.BindingFlags]'Instance,NonPublic'
$type = $assembly.GetType('ShotBrowser.GalleryWindow')
$dispatcher = [Windows.Threading.Dispatcher]::CurrentDispatcher
[Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Threading.DispatcherSynchronizationContext]::new($dispatcher))

function ImageFile($relative, $color) {
    $path = Join-Path $fixture $relative
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
    $bitmap = [Drawing.Bitmap]::new(72, 40)
    try {
        $bitmap.SetPixel(0, 0, [Drawing.Color]::FromName($color))
        $format = if ($path.EndsWith('.png')) { [Drawing.Imaging.ImageFormat]::Png } else { [Drawing.Imaging.ImageFormat]::Jpeg }
        $bitmap.Save($path, $format)
    } finally { $bitmap.Dispose() }
    return $path
}
function WaitUntil([scriptblock]$check) {
    $until = [DateTime]::UtcNow.AddSeconds(30)
    do {
        $dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::ApplicationIdle)
        if (& $check) { return }
        Start-Sleep -Milliseconds 20
    } while ([DateTime]::UtcNow -lt $until)
    throw "UI timeout: $($window.FindName('StatusText').Text)"
}
function Check($ok, $message) {
    if (!$ok) { throw "$message - $($window.FindName('StatusText').Text)" }
    Write-Output "PASS $message"
}
function Browser {
    $g = [Activator]::CreateInstance($type, $flags, $null, @([string]$managed), $null)
    $type.GetField('folder',$flags).SetValue($g,[string]$steam)
    $type.GetField('extraFolder',$flags).SetValue($g,'')
    $g.View.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.FrameworkElement]::LoadedEvent))
    return $g
}
function ImportFiles($device, $paths, $game = '') {
    $request = [Activator]::CreateInstance($assembly.GetType('ShotBrowser.ImportRequest'))
    $request.Platform = [Enum]::Parse($assembly.GetType('ShotBrowser.ImportPlatform'),$device)
    $request.Paths = [string[]]$paths
    $request.ManualGame = $game
    $request.MoveSources = $false
    $task = $type.GetMethod('ImportSelected',$flags).Invoke($gallery,@($request))
    WaitUntil { $task.IsCompleted }
    $task.GetAwaiter().GetResult() | Out-Null
}
function SelectPlatform($tag) {
    $selector = $window.FindName('PlatformList')
    $selector.SelectedItem = @($selector.Items | Where-Object {$_.Tag -eq $tag})[0]
}

try {
    $ps1 = ImageFile 'usb\PS5\CREATE\Screenshots\Horizon\Horizon_20261021152900123.jpg' Blue
    $ps2 = ImageFile 'usb\PS5\CREATE\Screenshots\Astro\Astro_20261021153101123.png' White
    $deck1 = ImageFile 'deck\userdata\10\760\remote\62229910\screenshots\20261022120212_1.jpg' Red
    $deck2 = ImageFile 'deck\62229910_20261022120212_1.png' Orange
    $null = ImageFile 'deck\userdata\10\760\remote\62229910\screenshots\thumbnails\20261022120212_1.jpg' Gray
    $null = ImageFile 'steam\userdata\3\760\remote\62229910\screenshots\20261101121200_1.jpg' Yellow
    $apps = [IO.Directory]::CreateDirectory((Join-Path $steam 'steamapps'))
    [IO.File]::WriteAllText((Join-Path $apps.FullName 'appmanifest_62229910.acf'), '"appid" "62229910" "name" "Fixture Game" "installdir" "demo"')
    $gallery = Browser; $window = $gallery.View; $film = $window.FindName('Filmstrip')
    WaitUntil { $film.Items.Count -eq 1 -and $window.FindName('ImportBtn').IsEnabled }
    ImportFiles PS5 (Join-Path $fixture 'usb')
    Check ($film.Items.Count -eq 2 -and $window.FindName('GameList').Items.Count -eq 3) 'PS5 per-game import'
    ImportFiles PS5 @($ps1,$ps2)
    Check ($film.Items.Count -eq 2) 'Overlapping file imports deduplicated'
    ImportFiles SteamDeck (Join-Path $fixture 'deck')
    $shot = $film.SelectedItem.Shot
    Check ($film.Items.Count -eq 1 -and $shot.Files.Count -eq 2 -and $shot.Files[0].EndsWith('.png')) 'Deck variants paired and thumbnail skipped'
    Check ($shot.GameName -eq 'Fixture Game' -and $shot.Platform -eq 'Steam Deck') 'AppID resolved and origin retained'
    Check (!( $window.FindName('ReplaceBtn').IsEnabled )) 'Imported items excluded from Steam replacement'
    SelectPlatform ''
    Check ($film.Items.Count -eq 4) 'Combined gallery'
    SelectPlatform 'Steam'
    Check ($film.Items.Count -eq 1 -and $window.FindName('ReplaceBtn').IsEnabled) 'Native gallery preserved'
    $window.Close()
    foreach ($path in @($ps1,$ps2,$deck1,$deck2)) { [IO.File]::Move($path, $path+'.detached') }
    $gallery = Browser; $window = $gallery.View; $film = $window.FindName('Filmstrip')
    WaitUntil { $film.Items.Count -eq 4 }
    SelectPlatform 'PS5'
    $copy = $film.SelectedItem.Shot.Files[0]
    Check ($copy.StartsWith($managed + '\',[StringComparison]::OrdinalIgnoreCase) -and [IO.File]::Exists($copy)) 'Restart without source media'
    $hash = (Get-FileHash -LiteralPath $copy).Hash
    Check ($hash -in @((Get-FileHash ($ps1+'.detached')).Hash,(Get-FileHash ($ps2+'.detached')).Hash)) 'Byte-exact managed copy'
    if ($TestRecycle) {
        WaitUntil { $window.FindName('DeleteBtn').IsEnabled }
        $task = $type.GetMethod('DeleteCurrent',$flags).Invoke($gallery,@())
        WaitUntil { $task.IsCompleted }
        $task.GetAwaiter().GetResult() | Out-Null
        Check (![IO.File]::Exists($copy)) 'Delete action recycled the managed copy'
    } else {
        [IO.File]::Move($copy, (Join-Path $fixture 'removed-copy'))
    }
    $window.FindName('RefreshBtn').RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Button]::ClickEvent))
    WaitUntil { $film.Items.Count -eq 1 }
    Check ([IO.File]::Exists($ps1+'.detached') -and [IO.File]::Exists($ps2+'.detached')) 'Removed copy stays absent; originals independent'
} finally {
    if ($window) { $window.Close() }
    $tmp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    if ((Split-Path -Parent $fixture) -eq $tmp -and (Split-Path -Leaf $fixture) -match '^sb-[0-9a-f]{10}$' -and (Test-Path -LiteralPath $fixture)) {
        Remove-Item -LiteralPath $fixture -Recurse -Force
    }
}
