# Windows PowerShell -STA, using only generated pictures under this project.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing, PresentationFramework, PresentationCore, WindowsBase
$project = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$binary = & (Join-Path $project 'Build.ps1') -PassThru | Select-Object -Last 1
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($binary))
$compare = $assembly.GetType('ShotBrowser.ImageMatch').GetMethod('SameScene', [Reflection.BindingFlags]'Static,NonPublic')
$fixture = Join-Path $project ('.qa-hd-' + [Guid]::NewGuid().ToString('N'))
$steam = Join-Path $fixture 'steam'
$external = Join-Path $fixture 'external'
$game = '62229999'
$stamp = '20261021121212_1'
$native = Join-Path $steam "userdata\198\760\remote\$game\screenshots"
$target = Join-Path $native "$stamp.jpg"
$backup = $target + '.shotbrowser-original'

function Write-Scene([string]$Path, [string]$Color, [int]$Scale = 1) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path)) | Out-Null
    $bitmap = [Drawing.Bitmap]::new(640 * $Scale, 360 * $Scale)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.Clear([Drawing.Color]::FromName($Color))
        $graphics.FillEllipse([Drawing.Brushes]::White, 100 * $Scale, 80 * $Scale, 150 * $Scale, 150 * $Scale)
        $format = if ($Path.EndsWith('.png')) { [Drawing.Imaging.ImageFormat]::Png } else { [Drawing.Imaging.ImageFormat]::Jpeg }
        $bitmap.Save($Path, $format)
    } finally {
        $graphics.Dispose()
        $bitmap.Dispose()
    }
}
function Assert-Review($Result, $Description) {
    if (!$Result) { throw $Description }
    Write-Output "PASS $Description"
}
function Find-Pairs {
    $catalog = [ShotBrowser.Catalog]::Scan($steam, $external)
    return [ShotBrowser.HdMatches]::Find($catalog.Shots, $game, $steam, $external, $null, [Threading.CancellationToken]::None)
}
function Test-DirectRejection([string]$Source) {
    $pair = [ShotBrowser.HdPair]::new()
    $pair.Source = $Source
    $pair.Target = $target
    $rejected = $false
    try { $null = [ShotBrowser.HdReplace]::Apply($pair) }
    catch { $rejected = $_.Exception.GetBaseException().GetType().Name -eq 'HdConflictException' }
    return $rejected -and (Get-FileHash -LiteralPath $target).Hash -eq $original -and ![IO.File]::Exists($backup)
}

try {
    Write-Scene $target Red
    $original = (Get-FileHash -LiteralPath $target).Hash
    $loose = Join-Path $external "$stamp.png"
    Write-Scene $loose Red
    $result = Find-Pairs
    Assert-Review ($result.Ambiguous -eq 1 -and $result.Pairs.Count -eq 0 -and (Test-DirectRejection $loose)) 'Timestamp alone cannot authorize a replacement'
    $wrongGame = Join-Path $external "31100_$stamp.png"
    [IO.File]::Move($loose, $wrongGame)
    Assert-Review ((Find-Pairs).Pairs.Count -eq 0 -and (Test-DirectRejection $wrongGame)) 'AppID mismatch leaves JPEG and backup path untouched'
    $wrongTime = Join-Path $external ($game + '_20261021121213_1.png')
    [IO.File]::Move($wrongGame, $wrongTime)
    Assert-Review ((Find-Pairs).Pairs.Count -eq 0 -and (Test-DirectRejection $wrongTime)) 'Timestamp mismatch rejected even with matching AppID and image'

    $candidate = Join-Path $external ($game + '_' + $stamp + '.png')
    Write-Scene $candidate Blue
    $result = Find-Pairs
    Assert-Review ($result.Pairs.Count -eq 1 -and (Test-DirectRejection $candidate)) 'Unrelated scene with identical name and dimensions rejected before writing'
    Assert-Review (!$compare.Invoke($null, @([string]$candidate,[string]$target))) 'Linked copies with different content fail the delete-time image check'
    $otherAccount = Join-Path $steam "userdata\199\760\remote\$game\screenshots\$stamp.jpg"
    Write-Scene $otherAccount Blue
    $result = Find-Pairs
    Assert-Review ($result.Pairs.Count -eq 0 -and $result.Ambiguous -eq 2) 'The same timestamp across accounts does not authorize either replacement'
    [IO.File]::Move($otherAccount, (Join-Path $fixture 'other-account.jpg'))
    $second = Join-Path $external "$game\$stamp.png"
    Write-Scene $second Red 2
    $rows = @([ShotBrowser.Catalog]::Scan($steam, $external).Shots | Where-Object { $_.Taken -eq [DateTime]::new(2026,10,21,12,12,12) })
    Assert-Review ($rows.Count -eq 3 -and @($rows | Where-Object { $_.Files.Count -ne 1 }).Count -eq 0 -and
        @($rows.Key | Select-Object -Unique).Count -eq 3) 'Conflicting copies have separate gallery rows with unique keys'
    $result = Find-Pairs
    Assert-Review ($result.Ambiguous -eq 1 -and $result.Pairs.Count -eq 0) 'Conflicting sources are skipped'

    [IO.File]::Move($candidate, (Join-Path $fixture 'different.png'))
    $result = Find-Pairs
    Assert-Review ($result.Pairs.Count -eq 1) 'Recognizes matching higher-resolution picture in AppID folder'
    Assert-Review ($compare.Invoke($null, @([string]$second,[string]$target))) 'Same scene tolerates normal JPEG artefacts and resolution differences'
    [IO.File]::Move($second, (Join-Path $fixture 'same.png'))
    Write-Scene $second Blue 2
    $rejected = $false
    try { $null = [ShotBrowser.HdReplace]::Apply($result.Pairs[0]) }
    catch { $rejected = $_.Exception.GetBaseException().GetType().Name -eq 'HdConflictException' }
    Assert-Review ($rejected -and (Get-FileHash -LiteralPath $target).Hash -eq $original -and ![IO.File]::Exists($backup)) 'Source changed after matching is rejected at commit time'
    [IO.File]::Move($second, (Join-Path $fixture 'changed.png'))
    [IO.File]::Move((Join-Path $fixture 'same.png'), $second)
    $changed = [ShotBrowser.HdReplace]::Apply($result.Pairs[0])
    Assert-Review ($changed -and (Get-FileHash -LiteralPath $backup).Hash -eq $original -and
        (Get-FileHash -LiteralPath $target).Hash -ne $original) 'Valid matching screenshot replaces JPEG and creates exact original backup'
    Assert-Review (![ShotBrowser.HdReplace]::Apply($result.Pairs[0]) -and (Get-FileHash -LiteralPath $backup).Hash -eq $original) 'Repeat replacement keeps the first backup'
} finally {
    $resolved = [IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -eq $project -and [IO.Path]::GetFileName($resolved) -match '^\.qa-hd-[a-f0-9]{32}$' -and [IO.Directory]::Exists($resolved)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
