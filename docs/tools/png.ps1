# Rasterises an SVG or HTML file to PNG with headless Chrome (no visible window).
#   powershell -File docs/tools/png.ps1 IN OUT.png WIDTH HEIGHT [SCALE]
param([string]$In, [string]$Out, [int]$Width, [int]$Height, [double]$Scale = 2)
$chrome = "C:\Program Files\Google\Chrome\Application\chrome.exe"
$profile = Join-Path $env:TEMP "mccel-chrome-shot"
if (-not [IO.Path]::IsPathRooted($Out)) { $Out = Join-Path (Get-Location) $Out }
$Out = [IO.Path]::GetFullPath($Out)
if (Test-Path $Out) { Remove-Item $Out }
$url = "file:///" + ((Resolve-Path $In).Path -replace '\\', '/') + "?t=" + [DateTime]::Now.Ticks
& $chrome --headless=new --disable-gpu --hide-scrollbars --no-first-run --no-default-browser-check `
    "--user-data-dir=$profile" --disk-cache-size=1 "--force-device-scale-factor=$Scale" "--window-size=$Width,$Height" `
    "--screenshot=$Out" "--default-background-color=00000000" $url 2>$null | Out-Null
Start-Sleep -Milliseconds 300
if (Test-Path $Out) { "ok $Out" } else { "failed"; exit 1 }
