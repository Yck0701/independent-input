$ErrorActionPreference = 'Stop'
$binaryDirectory = Join-Path $PSScriptRoot 'bin'
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('independent-input-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
$firstReport = Join-Path $scratch 'first.json'
$secondReport = Join-Path $scratch 'second.json'
$first = $null
$second = $null
$router = $null

function Start-TestComponent([string] $Name, [string] $Arguments, [bool] $Redirect) {
    $settings = [Diagnostics.ProcessStartInfo]::new()
    $settings.FileName = Join-Path $binaryDirectory $Name
    $settings.Arguments = $Arguments
    $settings.UseShellExecute = $false
    $settings.CreateNoWindow = $true
    $settings.RedirectStandardInput = $Redirect
    $settings.RedirectStandardOutput = $Redirect
    if ($Redirect) { $settings.StandardOutputEncoding = [Text.UTF8Encoding]::new($false) }
    return [Diagnostics.Process]::Start($settings)
}

function Read-Fixture([string] $Path) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        try {
            $data = Get-Content -LiteralPath $Path -Encoding UTF8 -Raw | ConvertFrom-Json
            if ($data.hwnd -and $data.editor) { return $data }
        } catch { }
        Start-Sleep -Milliseconds 25
    } while ($watch.Elapsed.TotalSeconds -lt 5)
    throw "Test fixture did not publish a window handle: $Path"
}

function Invoke-Input([hashtable] $Request, [bool] $ExpectedSuccess = $true) {
    $Request.id = [guid]::NewGuid().ToString('N')
    $json = $Request | ConvertTo-Json -Compress
    $asciiJson = [regex]::Replace($json, '[^\u0000-\u007F]', {
        param($match)
        '\u{0:x4}' -f [int][char]$match.Value[0]
    })
    $router.StandardInput.WriteLine($asciiJson)
    $router.StandardInput.Flush()
    $read = $router.StandardOutput.ReadLineAsync()
    if (-not $read.Wait(5000) -or $null -eq $read.Result) {
        throw "The router did not answer '$($Request.action)'."
    }
    $response = $read.Result | ConvertFrom-Json
    if ($response.id -ne $Request.id -or $response.ok -ne $ExpectedSuccess) {
        throw "Unexpected '$($Request.action)' response: $($read.Result)"
    }
    return $response.result
}

try {
    $first = Start-TestComponent 'InputFixture.exe' ('"{0}"' -f $firstReport) $false
    $second = Start-TestComponent 'InputFixture.exe' ('"{0}"' -f $secondReport) $false
    $left = Read-Fixture $firstReport
    $right = Read-Fixture $secondReport
    $router = Start-TestComponent 'IndependentInput.exe' '' $true

    $before = Invoke-Input @{action='state'}
    $null = Invoke-Input @{action='bind'; pid=$first.Id; hwnd=$right.hwnd} $false
    $null = Invoke-Input @{action='bind'; pid=$first.Id; hwnd=$left.hwnd}
    $null = Invoke-Input @{action='type'; control=$right.editor; text='must not arrive'} $false
    $null = Invoke-Input @{action='key'; control=$left.editor; key='CTRL+S'} $false
    $leftText = 'A ' + [char]0x4E2D + [char]0x6587 + [char]::ConvertFromUtf32(0x1F642)
    $null = Invoke-Input @{action='type'; text=$leftText}
    $null = Invoke-Input @{action='move'; x=30; y=90}
    $null = Invoke-Input @{action='click'; x=30; y=90}
    $null = Invoke-Input @{action='drag'; fromX=32; fromY=92; toX=112; toY=100; button='middle'}
    $leftEvents = Read-Fixture $firstReport
    if ($leftEvents.downs -ne 2 -or $leftEvents.ups -ne 2 -or $leftEvents.moves -lt 3) {
        throw 'The bound test window did not receive both pointer actions.'
    }

    $null = Invoke-Input @{action='bind'; pid=$second.Id; hwnd=$right.hwnd}
    $rightText = 'B ' + [char]0x72EC + [char]0x7ACB
    $null = Invoke-Input @{action='type'; control=$right.editor; text=$rightText}
    $null = Invoke-Input @{action='key'; control=$right.editor; key='BACKSPACE'}
    $actualRight = (Invoke-Input @{action='read'; control=$right.editor}).text
    $null = Invoke-Input @{action='bind'; pid=$first.Id; hwnd=$left.hwnd}
    $actualLeft = (Invoke-Input @{action='read'; control=$left.editor}).text
    $after = Invoke-Input @{action='state'}
    if (-not $after.overlayVisible) {
        # Binding a second window hides the cursor until the next pointer action.
        $null = Invoke-Input @{action='move'; x=30; y=90}
        $after = Invoke-Input @{action='state'}
    }
    $null = Invoke-Input @{action='stop'}

    if ($actualLeft -cne $leftText -or $actualRight -cne $rightText.Substring(0, $rightText.Length - 1)) {
        throw 'Directed text or Backspace did not produce the expected independent results.'
    }
    [pscustomobject]@{
        DistinctTargetProcesses = $first.Id -ne $second.Id
        IndependentUnicodeText = $true
        DirectedBackspace = $true
        RejectedWrongWindowAndControl = $true
        RejectedSystemShortcut = $true
        WindowClickAndDrag = $true
        OverlayWindowVisible = $after.overlayVisible
        ObservedCursorUnchanged = $before.cursor.x -eq $after.cursor.x -and $before.cursor.y -eq $after.cursor.y
        ObservedForegroundUnchanged = $before.foreground -eq $after.foreground
    } | ConvertTo-Json
} finally {
    foreach ($process in @($router, $first, $second)) {
        if ($null -ne $process) {
            try {
                if ($process -eq $router) {
                    $process.StandardInput.Close()
                } elseif (-not $process.HasExited) {
                    [void]$process.CloseMainWindow()
                }
                if (-not $process.WaitForExit(1000)) {
                    try { $process.Kill() }
                    catch { if (-not $process.WaitForExit(500)) { throw } }
                    $process.WaitForExit()
                }
            } finally {
                $process.Dispose()
            }
        }
    }
    foreach ($report in @($firstReport, $secondReport)) {
        if (Test-Path -LiteralPath $report) { Remove-Item -LiteralPath $report }
    }
    Remove-Item -LiteralPath $scratch
}
