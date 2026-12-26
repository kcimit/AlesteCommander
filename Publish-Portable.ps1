<#
Publishes Aleste Commander into a folder that can be carried to other computers, also to those without .NET:
    .\Publish-Portable.ps1 -Folder D:\AlesteCommander
Programs for toolbar buttons belong into "Programs" in that folder. Run this again after adding one, because it brings the versions of .NET that they need.
#>
param([Parameter(Mandatory)][string]$Folder)
$ErrorActionPreference = 'Stop'
$Folder = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Folder).TrimEnd('\')

dotnet publish "$PSScriptRoot\src\AlesteCommander" -c Release -o $Folder -v q --nologo
if ($LASTEXITCODE) { throw 'Publishing failed.' }

# What the program and its helpers ask for: the newest installed version of each main version.
$installed = Split-Path (Get-Command dotnet.exe).Source
$own = "$Folder\dotnet"; $new = "$own.new"; $old = "$own.old"
if ((Test-Path $own) -and -not (Test-Path "$own\host\fxr")) { throw "$own is something else and was not touched." }
$inUse = "A program from $Folder is still running. Close it and run this again. The .NET that was there has not been touched."
# Left behind when this was stopped before.
foreach ($rest in $new, $old) { if (Test-Path $rest) { try { Remove-Item $rest -Recurse -Force } catch { throw $inUse } } }
$wanted = Get-ChildItem $Folder -Recurse -File -Filter *.runtimeconfig.json | Where-Object { -not $_.FullName.StartsWith("$own\", 'OrdinalIgnoreCase') } | ForEach-Object {
    $options = (Get-Content $_.FullName -Raw | ConvertFrom-Json).runtimeOptions
    foreach ($framework in @($options.framework) + @($options.frameworks) | Where-Object { $_ }) {
        $main = ([version]($framework.version -replace '-.*')).Major
        "$($framework.name)|$main"
        "Microsoft.NETCore.App|$main" # all others stand on it
    }
} | Sort-Object -Unique
$parts = foreach ($one in $wanted) {
    $name, $main = $one -split '\|'
    $newest = Get-ChildItem "$installed\shared\$name" -Directory -ErrorAction Ignore | Where-Object { $_.Name -match "^$main\.[\d.]+$" } | Sort-Object { [version]$_.Name } | Select-Object -Last 1
    if (-not $newest) { throw "$name $main is needed, but not installed here." }
    "shared\$name\$($newest.Name)"
}
$parts = @($parts) + "host\fxr\$((Get-ChildItem "$installed\host\fxr" -Directory | Where-Object { $_.Name -match '^[\d.]+$' } | Sort-Object { [version]$_.Name } | Select-Object -Last 1).Name)"

# The old one goes only when the new one is complete. An open helper keeps its files, and without them no program here would start on a computer without .NET.
foreach ($part in $parts) {
    $null = New-Item -ItemType Directory -Force (Split-Path "$new\$part")
    Copy-Item "$installed\$part" "$new\$part" -Recurse
    ".NET: $part"
}
foreach ($text in 'LICENSE.txt', 'ThirdPartyNotices.txt') { if (Test-Path "$installed\$text") { Copy-Item "$installed\$text" $new } }
if (Test-Path $own) { try { [IO.Directory]::Move($own, $old) } catch { Remove-Item $new -Recurse -Force; throw $inUse } }
try { [IO.Directory]::Move($new, $own) } catch { if (Test-Path $old) { [IO.Directory]::Move($old, $own) }; throw }
if (Test-Path $old) { try { Remove-Item $old -Recurse -Force } catch { "Not needed any more, but still in use: $old" } }

# With a directory "config" beside it, the program keeps its settings there.
$config = "$Folder\config"; $before = "$env:APPDATA\AlesteCommander"
if (-not (Test-Path $config)) {
    $null = New-Item -ItemType Directory $config
    foreach ($item in 'settings.json', 'session.json', 'scripts') { if (Test-Path "$before\$item") { Copy-Item "$before\$item" $config -Recurse; "settings: $item" } }
}
"Ready: $Folder, $([int]((Get-ChildItem $Folder -Recurse -File | Measure-Object Length -Sum).Sum / 1MB)) MB"
