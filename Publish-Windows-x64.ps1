[CmdletBinding()]
param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'artifacts\win-x64'))
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -and $env:OS -ne 'Windows_NT') { throw 'Run on Windows with .NET 10 SDK.' }
$project = Join-Path $PSScriptRoot 'DotNetBundleStudio.csproj'
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Output already exists. Choose a new directory to avoid stale artifacts.' }
& dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishProfile=Windows-x64-SingleFile -p:PlatformTarget=x64 -o $OutputDirectory
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
$exe = Join-Path $OutputDirectory 'DotNetBundleStudio.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Expected executable missing.' }
$dlls = @(Get-ChildItem -LiteralPath $OutputDirectory -Recurse -File -Filter '*.dll')
if ($dlls.Count -ne 0) { throw "Single-file validation failed: $($dlls.Count) loose DLL(s). Do not distribute this output." }
$unexpected = @(Get-ChildItem -LiteralPath $OutputDirectory -Recurse -File | Where-Object { $_.FullName -ne $exe -and $_.Extension -notin '.txt','.md' })
if ($unexpected.Count -ne 0) { throw 'Unexpected publish output; inspect before distributing.' }
$hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  DotNetBundleStudio.exe" | Set-Content -LiteralPath (Join-Path $OutputDirectory 'SHA256SUMS.txt') -Encoding ascii
$notice = Join-Path $OutputDirectory 'NOTICES'
New-Item -ItemType Directory -Path $notice | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD-PARTY.md') -Destination $notice
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ThirdParty') -Destination $notice -Recurse
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'UI\monaco\LICENSE') -Destination (Join-Path $notice 'Monaco-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'UI\monaco\ThirdPartyNotices.txt') -Destination (Join-Path $notice 'Monaco-ThirdPartyNotices.txt')
Write-Host "Single-file publish output: $exe"
Write-Host "SHA-256: $hash"
Write-Host 'Native smoke test on a clean Windows machine is still required before release.'
