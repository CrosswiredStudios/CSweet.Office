[CmdletBinding()]
param([Parameter(Mandatory)][string] $Output)
$ErrorActionPreference = 'Stop'
$msi = @(Get-ChildItem $Output -Filter '*.msi')
if ($msi.Count -ne 1 -or (Get-ChildItem $Output -Filter '*.exe') -or
    $msi[0].Name -cnotmatch '^csweet-office-(\d+\.\d+\.\d+-\d+)-windows-x64\.msi$') { throw 'Expected one Windows preview MSI.' }
$build = $Matches[1]
$expectedSum = "$((Get-FileHash $msi[0].FullName).Hash.ToLowerInvariant())  $($msi[0].Name)"
if ([IO.File]::ReadAllText((Resolve-Path "$Output/SHA256SUMS")).TrimEnd() -cne $expectedSum) { throw 'Incorrect MSI checksum.' }
$programs = [Environment]::GetFolderPath('ProgramFiles')
$setup = Join-Path $programs 'CSweet\Office Setup'
$shortcut = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'C-Sweet Office.lnk'
$office = Join-Path $programs 'CSweet\Office'
$data = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'CSweet\Office'
if (@($setup, $office, $data | Where-Object { Test-Path -LiteralPath $_ }).Count) { throw 'Use a clean Windows test runner.' }
function Invoke-Msi([string] $Action, [string] $Ui = '/qn') {
    $log = [IO.Path]::GetFullPath((Join-Path $Output "msi-$Action.log"))
    $proc = Start-Process msiexec.exe -ArgumentList "/$Action `"$($msi[0].FullName)`" $Ui /norestart /l*v `"$log`"" -PassThru
    if (!$proc.WaitForExit(120000)) { throw "Windows Installer did not finish. See $log" }
    if ($proc.ExitCode -ne 0) { throw "Windows Installer returned $($proc.ExitCode). See $log" }
}
function Invoke-OfficePreflight {
    $job = [guid]::NewGuid()
    $shell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    $arguments = '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "{0}" -CheckOnly -JobId {1}' -f "$setup\Prepare-WindowsTestOffice.ps1", $job
    $probe = Start-Process $shell -ArgumentList $arguments -WindowStyle Hidden -PassThru -Wait
    $status = Join-Path $setup "status-$($job.ToString('N')).txt"
    [pscustomobject]@{ ExitCode = $probe.ExitCode; Message = Get-Content -LiteralPath $status -Raw -ErrorAction SilentlyContinue }
}
Invoke-Msi i '/qf'
try {
    # Exercise the same full-UI entry point as double-clicking the MSI. Cancel before any host changes.
    Add-Type -AssemblyName UIAutomationClient
    $root = [Windows.Automation.AutomationElement]::RootElement
    $windowTitle = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'C-Sweet Office Setup')
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    do {
        $window = $root.FindFirst([Windows.Automation.TreeScope]::Children, $windowTitle)
        if (!$window) { Start-Sleep -Milliseconds 300 }
    } until ($window -or [DateTime]::UtcNow -ge $deadline)
    if (!$window) {
        $root.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.Condition]::TrueCondition) |
            ForEach-Object { Write-Host "Window: $($_.Current.Name)" }
        Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" |
            Where-Object CommandLine -like '*Open-WindowsTestOffice.ps1*' | Select-Object ProcessId,SessionId | Out-Host
        throw 'Double-click installation did not open the Office setup wizard.'
    }
    foreach ($name in @('Install', 'Cancel')) {
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name)
        $button = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
        if (!$button -or !$button.Current.IsEnabled) { throw "Missing enabled wizard button: $name" }
    }
    $wizard = Get-Process -Id $window.Current.ProcessId
    # The legacy Windows PowerShell WinForms provider can expose a native button without InvokePattern.
    $invoke = $null
    if ($button.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$invoke)) {
        $invoke.Invoke()
    } else {
        Add-Type -Namespace OfficeInstallerTest -Name NativeButton -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool PostMessage(System.IntPtr window, uint message, System.IntPtr wParam, System.IntPtr lParam);
'@
        $handle = [IntPtr]$button.Current.NativeWindowHandle
        if ($handle -eq [IntPtr]::Zero -or ![OfficeInstallerTest.NativeButton]::PostMessage($handle, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)) {
            throw 'Could not click Cancel in the installed Office wizard.'
        }
    }
    if (!$wizard.WaitForExit(15000)) { throw 'Cancelling the wizard did not close it.' }
    & (Join-Path $PSScriptRoot 'Test-WindowsPreviewContinuation.ps1') -Launcher (Join-Path $setup 'Open-WindowsTestOffice.ps1')
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut)
    if (!(Test-Path $shortcut) -or $link.Arguments -notlike "*$setup\Open-WindowsTestOffice.ps1*") { throw 'The Start menu launcher is missing.' }
    . (Join-Path $setup 'CSweet.OfficeRelease.ps1')
    $manifest = Read-CSweetSignedReleaseManifest ([IO.File]::ReadAllText("$setup\office-bootstrap.p7m.b64")) "$setup\office-release-signer.cer"
    $version = $manifest.officeVersion
    if ("windows-test-$build" -cne [IO.File]::ReadAllText("$setup\test-build.txt") -or !$build.StartsWith("$version-")) { throw 'The installed manifest and MSI build differ.' }
    $support = @($manifest.assets | Where-Object name -CEQ "csweet-office-$version-windows-support.zip")
    $dest = Join-Path $Output 'support'
    $parts = [Collections.Generic.List[string]]::new()
    $verified = Receive-CSweetOfficeAsset $support[0] $dest -OnPart { param($number, $count) $parts.Add("$number/$count") }
    if (($parts -join ',') -cne '1/1') { throw 'The download did not report its part count.' }
    if (!(Test-Path "$verified\scripts\windows\Initialize-CSweetWindowsIsolationTest.ps1") -or
        (Get-FileHash "$verified\scripts\windows\office-release-signer.cer").Hash -ne (Get-FileHash "$setup\office-release-signer.cer").Hash) {
        throw 'The real release support payload does not match the installed bootstrap.'
    }
    if (Get-Service -Name 'CSweet.Office.*' -ErrorAction SilentlyContinue) { throw 'Services were registered before certification and pairing.' }
    $result = Invoke-OfficePreflight
    if ($result.ExitCode -ne 0) { throw "Clean Office preflight failed: $($result.Message)" }
    [void][IO.Directory]::CreateDirectory($data)
    $storedFile = Join-Path $data 'fixture.txt'
    try {
        $result = Invoke-OfficePreflight
        if ($result.ExitCode -ne 0 -or ![IO.Directory]::Exists($data)) {
            throw "An empty Office data folder should be kept and allow setup: $($result.Message)"
        }
        [IO.File]::WriteAllText($storedFile, 'existing Office data')
        [IO.File]::SetAttributes($storedFile, [IO.FileAttributes]::Hidden)
        $result = Invoke-OfficePreflight
        if ($result.ExitCode -ne 1 -or $result.Message -notlike "Earlier Office data remains at $data.*" -or
            [IO.File]::ReadAllText($storedFile) -ne 'existing Office data') {
            throw "Setup did not identify and preserve existing Office data: $($result.Message)"
        }
    } finally {
        [IO.File]::Delete($storedFile)
        [IO.Directory]::Delete($data, $false)
    }
    # Installation files still need removal even when Office has no services.
    $existing = New-Item -ItemType Directory -Path $office -ErrorAction Stop
    try {
        $result = Invoke-OfficePreflight
        if ($result.ExitCode -ne 1 -or $result.Message -notlike "Earlier Office installation files remain at $office.*") {
            throw "Setup did not identify the previous installation folder: $($result.Message)"
        }
    } finally { [IO.Directory]::Delete($existing.FullName, $false) }
} finally { Invoke-Msi x }
if ((Test-Path $setup) -or (Test-Path $shortcut)) { throw 'Test setup did not uninstall cleanly.' }
Write-Host 'Verified MSI checksum, full-UI MSI launching the wizard, Cancel, Start menu launcher, signed support download, existing Office checks, and uninstall.'
