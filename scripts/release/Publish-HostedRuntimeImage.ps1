param(
    [Parameter(Mandatory)][string] $InputDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string] $SourceCommit,
    [switch] $PrepareOnly
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/OfficeBundleTransport.ps1"
$repository = 'CrosswiredStudios/CSweet.Office'
$profilePath = Join-Path $InputDirectory 'guest-image-profile.json'
$profile = Get-Content -Raw -LiteralPath $profilePath | ConvertFrom-Json
$disk = Get-Item -LiteralPath (Join-Path $InputDirectory 'csweet-agent-guest.vhdx')
$digest = (Get-FileHash -LiteralPath $disk.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
if ($profile.guestImageSha256 -cne $digest -or $profile.guestBrokerProtocolVersion -cne '1.1' -or
    $profile.environmentProfile -cne 'software-development-polyglot-v1') { throw 'Runtime disk or guest profile mismatch.' }
$tag = "runtime-ubuntu-$($digest.Substring(0,12))"
$stage = New-Item -ItemType Directory -Path $OutputDirectory -ErrorAction Stop
Copy-Item -LiteralPath $profilePath -Destination $stage.FullName
$copy = Join-Path $stage.FullName $disk.Name
Copy-Item -LiteralPath $disk.FullName -Destination $copy
$transport = New-OfficeBundleTransport -ArchivePath $copy -BaseUrl "https://github.com/$repository/releases/download/$tag"
if ($transport.sha256 -cne $digest) { throw 'Staging changed the runtime image.' }
if ($PrepareOnly) { return }
$assets = @(Get-ChildItem -LiteralPath $stage.FullName -File | ForEach-Object FullName)
# Create a new tag only. A failed upload remains a draft for inspection.
& gh release create $tag --repo $repository --target $SourceCommit --draft --latest=false --title "Ubuntu agent runtime $($digest.Substring(0,12))" --notes "Runtime image SHA-256: $digest. Guest broker 1.1. Destination hosts certify the image before use." @assets
if ($LASTEXITCODE) { throw 'Runtime candidate upload failed. Check for an incomplete draft before retrying.' }
& gh release edit $tag --repo $repository --draft=false --latest=false
if ($LASTEXITCODE) { throw 'Runtime candidate publication failed.' }
