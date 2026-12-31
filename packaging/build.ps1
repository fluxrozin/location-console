#Requires -Version 7.4
<#
.SYNOPSIS
  インストーラー、ZIP 版、対応するソースの ZIP を dist/ に作る。
.DESCRIPTION
  必要なもの: .NET SDK、uv、Inno Setup 7（iscc に PATH が通っていること）、git。
#>
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$root = Split-Path $PSScriptRoot
$work = Join-Path $root 'artifacts'
$stage = Join-Path $work 'stage'
$app = Join-Path $stage 'app'
$python = Join-Path $app 'device-host\python'
$licenses = Join-Path $stage 'licenses'
$dist = Join-Path $root 'dist'
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)).SelectSingleNode('//Version').InnerText
# pillow: 使わない画面配信の機能だけが読み込む。脆弱性の修正版がないため入れない。
# av: 同上。含まれる FFmpeg、x264、x265 のソースを用意できないため入れない。
# enum-compat: 中身のない互換用パッケージ。
$excluded = 'pillow', 'av', 'enum-compat'

Write-Host "== Location Console $version =="
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage, $dist | Out-Null

Write-Host '== アプリ =='
dotnet publish (Join-Path $root 'src\LocationConsole') -c Release -r win-x64 --self-contained -o $app `
    -p:RestoreLockedMode=true -p:DebugType=none --nologo -v quiet
Get-ChildItem $app -Filter *.pdb | Remove-Item

Write-Host '== Python =='
# .venv は作成した PC の Python に依存するため、元の Python をコピーして使う。
# uv の共有 Python を書き換えないよう、パッケージは必ず --target で入れる。
$project = Join-Path $root 'device-host'
uv sync --project $project --frozen --quiet
$base = & (Join-Path $project '.venv\Scripts\python.exe') -I -c 'import sys; print(sys.base_prefix)'
New-Item -ItemType Directory -Force $python | Out-Null
Copy-Item (Join-Path $base '*') $python -Recurse
$site = Join-Path $python 'Lib\site-packages'
Remove-Item $site -Recurse -Force
$requirements = Join-Path $work 'requirements.txt'
uv export --project $project --frozen --no-dev --no-emit-project --quiet -o $requirements `
    @($excluded | ForEach-Object { '--no-emit-package', $_ })
$install = 'pip', 'install', '--quiet', '--no-deps', '--target', $site, '--python', (Join-Path $base 'python.exe')
uv @install --require-hashes --only-binary :all: -r $requirements
uv @install $project

# 実行に使わないものと、作成した PC のパスが残るものを除く。
'include', 'libs', 'tcl', 'Scripts', 'Lib\test', 'Lib\idlelib', 'Lib\tkinter', 'Lib\turtledemo', 'Lib\ensurepip', 'Lib\site-packages\bin',
'Lib\site-packages\adodbapi', 'Lib\site-packages\pythonwin', 'Lib\site-packages\isapi' |
    ForEach-Object { Join-Path $python $_ } | Where-Object { Test-Path $_ } | Remove-Item -Recurse -Force
Get-ChildItem $python -Recurse -Include 'direct_url.json', '_tkinter.pyd', 'tcl*.dll', 'tk*.dll' | Remove-Item
Get-ChildItem $python -Recurse -Directory -Filter __pycache__ | Remove-Item -Recurse -Force

$bundled = Join-Path $python 'python.exe'
Write-Host '== ライセンス =='
& $bundled -I -B -X utf8 (Join-Path $PSScriptRoot 'collect.py') licenses $site $app $licenses
New-Item -ItemType Directory -Force (Join-Path $licenses 'cpython') | Out-Null
Copy-Item (Join-Path $base 'LICENSE.txt') (Join-Path $licenses 'cpython')
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $licenses 'LocationConsole-LICENSE.txt')
Copy-Item (Join-Path $project 'LICENSE') (Join-Path $licenses 'device-host-LICENSE.txt')
Copy-Item (Join-Path $PSScriptRoot 'licenses-readme.txt') (Join-Path $licenses 'README.txt')

# 先に作っておくと初回の起動が速く、導入後にファイルが増えない。
& $bundled -I -B -X utf8 -m compileall -q -f -j 0 --invalidation-mode unchecked-hash -s $python -p python (Join-Path $python 'Lib') | Out-Null
& $bundled -I -B -X utf8 -c 'import location_console_host.__main__'

Write-Host '== 混入の検査 =='
$traces = @($env:USERPROFILE, $env:USERPROFILE.Replace('\', '/'), $env:USERPROFILE.Replace('\', '\\'))
$found = & $bundled -I -B -X utf8 (Join-Path $PSScriptRoot 'find_traces.py') $stage @traces
if ($found) { throw "作成した PC のパスが残っています:`n$($found -join "`n")" }

Write-Host '== インストーラー =='
iscc /Qp "/DAppVersion=$version" "/DStage=$stage" "/O$dist" (Join-Path $PSScriptRoot 'LocationConsole.iss')

Write-Host '== ZIP 版 =='
# 版ごとのフォルダーに入れ、別の版の上に展開されて混ざるのを防ぐ。
$zip = Join-Path $dist "LocationConsole-$version-portable.zip"
if (Test-Path $zip) { Remove-Item $zip }
$archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
try {
    $add = {
        param($path, $name)
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $path, "LocationConsole-$version/$name", 'SmallestSize')
    }
    & $add (Join-Path $PSScriptRoot 'portable-readme.txt') 'README.txt'
    foreach ($file in Get-ChildItem $stage -Recurse -File -Force) {
        & $add $file.FullName ([IO.Path]::GetRelativePath($stage, $file.FullName).Replace('\', '/'))
    }
} finally { $archive.Dispose() }

Write-Host '== ソース =='
$source = Join-Path $work 'source'
if (Test-Path $source) { Remove-Item $source -Recurse -Force }
$own = Join-Path $source 'location-console'
Push-Location $root
try {
    foreach ($file in git -c core.quotepath=false ls-files --cached --others --exclude-standard) {
        if (-not (Test-Path $file)) { continue }
        $target = Join-Path $own $file
        New-Item -ItemType Directory -Force (Split-Path $target) | Out-Null
        Copy-Item $file $target
    }
} finally { Pop-Location }
& $bundled -I -B -X utf8 (Join-Path $PSScriptRoot 'collect.py') sources $site (Join-Path $project 'uv.lock') (Join-Path $work 'sdist') (Join-Path $source 'python-packages')
$zip = Join-Path $dist "LocationConsole-$version-source.zip"
if (Test-Path $zip) { Remove-Item $zip }
[IO.Compression.ZipFile]::CreateFromDirectory($source, $zip)

Get-ChildItem $dist -Filter "*$version*" | ForEach-Object {
    '{0}  {1:N1} MB  SHA-256 {2}' -f $_.Name, ($_.Length / 1MB), (Get-FileHash $_.FullName).Hash
}
