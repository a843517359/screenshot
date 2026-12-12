param([switch]$Launch, [switch]$PassThru)

$ErrorActionPreference = 'Stop'
$sources = @('App.cs', 'Catalog.cs', 'SteamAppNames.cs', 'FileActions.cs', 'HdMatches.cs', 'HdEncoder.cs', 'HdReplace.cs')
$sources += @('ImportSources.cs', 'ImportedLibrary.cs', 'ImportWorkflow.cs', 'ImportDialog.cs')
$sources += @('AlbumTransfer.cs', 'GalleryArchive.cs', 'ArchiveDialog.cs', 'ImageMatch.cs', 'AvifPreview.cs')
$exe = Join-Path $PSScriptRoot 'ShotBrowser.exe'
$needsBuild = $true
if ($Launch -or $PassThru) {
    $inputs = $sources + @('MainWindow.xaml', 'ImportDialog.xaml', 'ArchiveDialog.xaml', 'app.manifest', 'ShotBrowser.ico', 'Build.ps1')
    $latest = ($inputs | ForEach-Object {
        (Get-Item -LiteralPath (Join-Path $PSScriptRoot $_)).LastWriteTimeUtc
    } | Sort-Object -Descending | Select-Object -First 1)
    $needsBuild = !(Test-Path -LiteralPath $exe) -or [IO.File]::GetLastWriteTimeUtc($exe) -lt $latest
    if ($needsBuild -and (Test-Path -LiteralPath $exe)) {
        # An open browser can keep its executable locked while new sources are built.
        try { [IO.File]::Open($exe, 'Open', 'ReadWrite', 'None').Dispose() }
        catch [IO.IOException] {
            $cache = Join-Path $PSScriptRoot ('build\' + $latest.Ticks)
            [IO.Directory]::CreateDirectory($cache) | Out-Null
            $exe = Join-Path $cache 'ShotBrowser.exe'
            $needsBuild = !(Test-Path -LiteralPath $exe) -or [IO.File]::GetLastWriteTimeUtc($exe) -lt $latest
        }
    }
}
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (!(Test-Path (Join-Path $framework 'csc.exe'))) {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
}
$references = @('WPF\PresentationFramework.dll', 'WPF\PresentationCore.dll',
    'WPF\WindowsBase.dll', 'System.Xaml.dll', 'System.Windows.Forms.dll', 'System.Core.dll', 'System.dll')
$compilerArgs = @('/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/codepage:65001',
    '/win32manifest:app.manifest', '/win32icon:ShotBrowser.ico',
    '/resource:MainWindow.xaml,ShotBrowser.MainWindow.xaml', '/resource:ImportDialog.xaml,ShotBrowser.ImportDialog.xaml',
    '/resource:ArchiveDialog.xaml,ShotBrowser.ArchiveDialog.xaml', ('/out:' + $exe))
foreach ($reference in $references) { $compilerArgs += '/r:' + (Join-Path $framework $reference) }
Push-Location $PSScriptRoot
try {
    if ($needsBuild) {
        & (Join-Path $framework 'csc.exe') @compilerArgs @sources
        if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    }
    if ($Launch) {
        Start-Process -FilePath $exe -WorkingDirectory $PSScriptRoot
    }
    if ($PassThru) { Write-Output $exe }
} finally { Pop-Location }
