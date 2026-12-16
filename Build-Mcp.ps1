param([switch]$Package)
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$destination = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Force -Path $destination | Out-Null
$binary = Join-Path $destination 'IndependentInputMcp.exe'
$sources = @('McpServer.cs', 'PluginTargets.cs', 'PluginPreview.cs', 'CursorDemo.cs',
    'Program.cs', 'WindowInput.cs', 'AccessibleTextTarget.cs', 'CursorArt.cs', 'CursorOverlay.cs', 'PointerDisplay.cs') |
    ForEach-Object { Join-Path $PSScriptRoot $_ }
$references = @('/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', '/reference:System.Web.Extensions.dll')
$frameworkWpf = Join-Path (Split-Path $compiler) 'WPF'
$references += @('UIAutomationClient.dll', 'UIAutomationTypes.dll', 'WindowsBase.dll') |
    ForEach-Object { "/reference:$(Join-Path $frameworkWpf $_)" }
& $compiler /nologo /optimize+ /target:exe /platform:x64 /main:IndependentInput.McpServer @references "/out:$binary" @sources
if ($LASTEXITCODE -ne 0) { throw "Native MCP compilation failed ($LASTEXITCODE)." }
if ($Package) {
    $manifest = Join-Path $PSScriptRoot 'manifest.json'
    $version = (Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json).version
    $release = Join-Path $PSScriptRoot "release/$version"
    New-Item -ItemType Directory -Force -Path $release | Out-Null
    $archivePath = Join-Path $release 'independent-input-windows-x64.zip'
    $tempPath = Join-Path $release ([Guid]::NewGuid().ToString('N') + '.tmp')
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    try {
        $zip = [System.IO.Compression.ZipFile]::Open($tempPath, 'Create')
        try {
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $binary, 'native/IndependentInputMcp.exe') | Out-Null
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $manifest, 'manifest.json') | Out-Null
        } finally { $zip.Dispose() }
        Move-Item -LiteralPath $tempPath -Destination $archivePath -Force
    } finally { if (Test-Path -LiteralPath $tempPath) { Remove-Item -LiteralPath $tempPath } }
}
