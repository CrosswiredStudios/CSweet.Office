[CmdletBinding()]
param([string] $Launcher)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$Launcher) { $Launcher = Join-Path $PSScriptRoot '../release/windows-test/Open-WindowsTestOffice.ps1' }
Add-Type -AssemblyName System.Windows.Forms
$root = Join-Path ([IO.Path]::GetTempPath()) ('office-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$setupDir = Join-Path $root 'Office Setup'
$officeDir = Join-Path $root 'Office'
$fixtureBuild = 'windows-test-0.0.1-1'
$wizardPath = Join-Path $setupDir 'Open-WindowsTestOffice.ps1'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\RunOnce'
$fixture = @{ Command = ''; Attempts = 0; ClickInstall = $true; TimedOut = $false }

# Run the packaged wizard with an isolated payload, simulated worker exits and an in-memory RunOnce key.
function Test-Path { param($LiteralPath) if ($LiteralPath -cne $runKey) { throw "Unexpected probe: $LiteralPath" }; return $true }
function New-ItemProperty {
    param($LiteralPath, $Name, $Value, $PropertyType, [switch] $Force)
    if ($LiteralPath -cne $runKey -or $Name -cne "CSweet.Office.Setup.$fixtureBuild") { throw 'Unexpected sign-in registration.' }
    $fixture.Command = $Value
}
function Remove-ItemProperty {
    param($LiteralPath, $Name, $ErrorAction)
    if ($LiteralPath -cne $runKey -or $Name -cne "CSweet.Office.Setup.$fixtureBuild") { throw 'Unexpected sign-in cleanup.' }
    $fixture.Command = ''
}
function Start-Process {
    param($FilePath, $ArgumentList, $Verb, $WindowStyle, [switch] $PassThru, $ErrorAction)
    if ($Verb -ne 'RunAs' -or $ArgumentList -notlike "*$setupDir\Prepare-WindowsTestOffice.ps1*") { throw 'Unexpected worker launch.' }
    $fixture.Attempts++
    $exitCode = 3010
    if ($fixture.Attempts -eq 2) {
        [void][IO.Directory]::CreateDirectory((Join-Path $officeDir 'payload'))
        [IO.File]::WriteAllText((Join-Path $officeDir 'payload\runtime-manifest.json'), '{}')
        [IO.File]::WriteAllText((Join-Path $officeDir 'windows-test-build.txt'), $fixtureBuild)
        [IO.File]::WriteAllText((Join-Path $officeDir 'Open-CSweetOffice.ps1'),
            '[IO.File]::AppendAllText((Join-Path $PSScriptRoot "browser-opened"), "once")')
        $exitCode = 0
    }
    $worker = [pscustomobject]@{ HasExited = $true; ExitCode = $exitCode }
    $worker | Add-Member ScriptMethod Dispose {}
    return $worker
}

$driver = [Windows.Forms.Timer]::new()
$driver.Interval = 100
$driver.add_Tick({
    $window = [Windows.Forms.Application]::OpenForms | Select-Object -First 1
    if (!$window) { return }
    if ([DateTime]::UtcNow -gt $deadline) { $fixture.TimedOut = $true; $window.Close(); return }
    foreach ($control in $window.Controls) {
        if ($control -isnot [Windows.Forms.Button] -or !$control.Visible -or !$control.Enabled) { continue }
        if ($fixture.ClickInstall -and $control.Text -eq 'Install') {
            $fixture.ClickInstall = $false
            $control.PerformClick()
            return
        }
        if ($fixture.Command -and $control.Text -eq 'Close') { $control.PerformClick(); return }
    }
})
try {
    [void][IO.Directory]::CreateDirectory($setupDir)
    [IO.File]::Copy((Resolve-Path $Launcher).Path, $wizardPath)
    [IO.File]::WriteAllText((Join-Path $setupDir 'test-build.txt'), $fixtureBuild)
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $driver.Start()
    & $wizardPath
    $shell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    $expected = '"{0}" -NoProfile -STA -w Hidden -ep RemoteSigned -File "{1}" -ResumeBuild "{2}"' -f $shell, $wizardPath, $fixtureBuild
    if ($fixture.TimedOut -or $fixture.Attempts -ne 1 -or $fixture.Command -cne $expected) {
        throw "Restart registration failed (timed out: $($fixture.TimedOut), worker attempts: $($fixture.Attempts), expected command length: $($expected.Length), registered length: $($fixture.Command.Length))."
    }
    & $wizardPath -ResumeBuild 'windows-test-0.0.0-1'
    if ($fixture.Attempts -ne 1) { throw 'Stale sign-in command resumed another build.' }

    # Simulate the next sign-in. The driver never presses Install or Open Office on this launch.
    & $wizardPath -ResumeBuild $fixtureBuild
    if ($fixture.TimedOut -or $fixture.Attempts -ne 2 -or $fixture.Command -or
        [IO.File]::ReadAllText((Join-Path $officeDir 'browser-opened')) -cne 'once') {
        throw 'Setup did not continue and open the browser launcher exactly once.'
    }
    Write-Host 'Verified restart registration, stale build rejection, automatic resume and browser handoff.'
} finally {
    $driver.Dispose()
    if ([IO.Path]::GetDirectoryName($root) -eq [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') -and
        [IO.Path]::GetFileName($root) -match '^office-[0-9a-f]{8}$' -and [IO.Directory]::Exists($root)) {
        [IO.Directory]::Delete($root, $true)
    }
}
