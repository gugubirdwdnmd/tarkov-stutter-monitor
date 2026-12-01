[CmdletBinding(DefaultParameterSetName = 'CompileOnly')]
param(
    [Parameter(ParameterSetName = 'Local', Mandatory = $true)]
    [string]$PresentMonPath,
    [Parameter(ParameterSetName = 'Download', Mandatory = $true)]
    [switch]$FetchPresentMon,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist')
)

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'The x64 .NET Framework C# compiler is required.'
}

$output = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$sources = @(
    'TarkovMonitor.cs',
    'TarkovMetrics.cs',
    'TarkovProSensors.cs',
    'TarkovStutterWindow.cs',
    'TarkovProcessAudit.cs',
    'TarkovGameWatch.cs',
    'TarkovRecording.cs',
    'TarkovTraceCleanup.cs',
    'TarkovDiagnostics.cs',
    'DiagnosisWindow.cs'
) | ForEach-Object { Join-Path $PSScriptRoot $_ }
$manifest = Join-Path $PSScriptRoot 'TarkovMonitor.manifest'
$icon = Join-Path $PSScriptRoot 'TarkovMonitor.ico'
$exe = Join-Path $output 'TarkovMonitor.exe'
$compilerOptions = @(
    '/nologo', '/langversion:5', '/codepage:65001', '/target:winexe', '/platform:x64', '/optimize+',
    '/r:System.Management.dll', '/r:System.IO.Compression.dll', '/r:System.IO.Compression.FileSystem.dll', '/r:System.Xml.Linq.dll',
    "/win32manifest:$manifest", "/win32icon:$icon", "/out:$exe"
)
& $compiler @compilerOptions @sources
if ($LASTEXITCODE -ne 0) { throw "Compilation failed (exit code $LASTEXITCODE)." }

if ($FetchPresentMon -or $PresentMonPath) {
    $name = 'PresentMon-2.6.0-x64.exe'
    $expectedHash = 'b2a706bc6ad475749e3b7e3409263aa1e6906d45bdcf993f6dbc0f660188f1af'
    $destination = Join-Path $output $name
    $download = $null
    try {
        if ($FetchPresentMon) {
            $download = Join-Path $output ([Guid]::NewGuid().ToString('N') + '.download')
            $uri = "https://github.com/GameTechDev/PresentMon/releases/download/v2.6.0/$name"
            Invoke-WebRequest -Uri $uri -OutFile $download -UseBasicParsing
            $engine = $download
        }
        else {
            $engine = (Get-Item -LiteralPath $PresentMonPath).FullName
        }
        if ((Get-FileHash -LiteralPath $engine -Algorithm SHA256).Hash -ne $expectedHash) {
            throw 'PresentMon does not match the SHA-256 of the official v2.6.0 x64 release.'
        }
        if ($engine -ne $destination) { Copy-Item -LiteralPath $engine -Destination $destination -Force }
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'PresentMon-LICENSE.txt') -Destination $output -Force
    }
    finally {
        if ($download -and (Test-Path -LiteralPath $download)) { Remove-Item -LiteralPath $download }
    }
}

Write-Output $exe
