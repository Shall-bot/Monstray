# Rebuilds the README screenshots and demo GIF into docs/img.
#   powershell -ExecutionPolicy Bypass -File tools\readme-media\make.ps1
# Needs the .NET 10 SDK and ffmpeg on PATH (winget install Gyan.FFmpeg). The Monstray windows show briefly
# on screen while it runs; the pictures are drawn from the windows themselves, not from the screen.
$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$img  = Join-Path $repo 'docs\img'
$tmp  = Join-Path ([IO.Path]::GetTempPath()) 'MonstrayReadmeMedia'
New-Item -ItemType Directory -Force $tmp | Out-Null

dotnet build (Join-Path $PSScriptRoot 'ReadmeMedia.csproj') -c Release -o (Join-Path $tmp 'bin') | Out-Null
$p = Start-Process (Join-Path $tmp 'bin\MonstrayReadmeMedia.exe') -ArgumentList "`"$tmp`"" -PassThru
$p.WaitForExit()
Get-Content (Join-Path $tmp 'readme_media_log.txt')

Copy-Item (Join-Path $tmp 'readme_*.png') $img -Force
$w, $h, $fps = (Get-Content (Join-Path $tmp 'demo.txt')).Split(' ')
$raw = Join-Path $tmp 'demo.raw'
$filters = "fps=15,scale=800:-1:flags=lanczos,split[a][b];[a]palettegen=max_colors=256:stats_mode=full[p];[b][p]paletteuse=dither=bayer:bayer_scale=4:diff_mode=rectangle"
ffmpeg -v error -y -f rawvideo -pix_fmt bgra -s "${w}x${h}" -r $fps -i $raw -filter_complex $filters -loop 0 (Join-Path $img 'readme_demo.gif')
Remove-Item $raw
Get-Item (Join-Path $img 'readme_*') | Select-Object Name, Length
