$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    throw "C# compiler not found: $csc"
}

$dist = Join-Path $root 'dist'
$src = Join-Path $root 'src'
New-Item -ItemType Directory -Force -Path $dist | Out-Null

$common = @(
    '/nologo',
    '/optimize+',
    '/platform:anycpu',
    '/r:System.dll',
    '/r:System.Core.dll'
)

$appOut = Join-Path $dist 'Moon.exe'
$appArgs = $common + @(
    '/target:winexe',
    ('/win32manifest:' + (Join-Path $src 'app.manifest')),
    ('/win32icon:' + (Join-Path $src 'app.ico')),
    ('/resource:' + (Join-Path $src 'app.ico') + ',Moon.app.ico'),
    ('/out:' + $appOut),
    '/r:System.Drawing.dll',
    '/r:System.Windows.Forms.dll',
    (Join-Path $src 'Core.cs'),
    (Join-Path $src 'Program.cs')
)
& $csc @appArgs
if ($LASTEXITCODE -ne 0) {
    throw "Application build failed with exit code $LASTEXITCODE"
}

# The build workspace can carry a Low mandatory label. Browsers and Explorer
# launch a low-labeled executable at Low integrity, which blocks tray/registry
# access. Mark only the build output as Medium so local builds launch normally.
& icacls.exe $dist /setintegritylevel '(OI)(CI)M' /T /C /Q | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to set Medium integrity label on build output"
}

Write-Host "Built: $appOut"
