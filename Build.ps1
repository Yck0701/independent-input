param([string] $OutputDirectory = (Join-Path $PSScriptRoot 'bin'))
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$output = $OutputDirectory
New-Item -ItemType Directory -Path $output -Force | Out-Null
$references = @('/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', '/reference:System.Web.Extensions.dll')
$frameworkWpf = Join-Path (Split-Path $compiler) 'WPF'
$automationReferences = @('UIAutomationClient.dll', 'UIAutomationTypes.dll', 'WindowsBase.dll') |
    ForEach-Object { "/reference:$(Join-Path $frameworkWpf $_)" }
$routerSources = @('Program.cs', 'CursorOverlay.cs', 'CursorArt.cs', 'WindowInput.cs', 'AccessibleTextTarget.cs') |
    ForEach-Object { Join-Path $PSScriptRoot $_ }
& $compiler /nologo /target:exe /platform:x64 @references @automationReferences "/out:$output\IndependentInput.exe" @routerSources
if ($LASTEXITCODE -ne 0) { throw "Input router compilation failed ($LASTEXITCODE)." }
& $compiler /nologo /target:winexe /platform:x64 @references "/out:$output\InputFixture.exe" (Join-Path $PSScriptRoot 'InputFixture.cs')
if ($LASTEXITCODE -ne 0) { throw "Input fixture compilation failed ($LASTEXITCODE)." }
& $compiler /nologo /target:winexe /platform:x64 @references "/out:$output\AiCursorDemo.exe" (Join-Path $PSScriptRoot 'CursorDemo.cs')
if ($LASTEXITCODE -ne 0) { throw "Visible cursor demo compilation failed ($LASTEXITCODE)." }
