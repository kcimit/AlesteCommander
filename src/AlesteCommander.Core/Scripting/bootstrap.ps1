$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false

$global:AcPipe = New-Object System.IO.Pipes.NamedPipeClientStream '.', $env:ALESTE_PIPE, 'InOut'
$global:AcPipe.Connect(5000)
$global:AcReader = New-Object System.IO.StreamReader $global:AcPipe, (New-Object System.Text.UTF8Encoding $false)
$global:AcWriter = New-Object System.IO.StreamWriter $global:AcPipe, (New-Object System.Text.UTF8Encoding $false)
$global:AcWriter.AutoFlush = $true
$global:AcWriter.NewLine = "`n"

function global:Invoke-AcRequest([string]$Method, [hashtable]$Arguments = @{}) {
    $global:AcWriter.WriteLine((@{ method = $Method; args = $Arguments } | ConvertTo-Json -Compress -Depth 6))
    $reply = $global:AcReader.ReadLine() | ConvertFrom-Json
    if ($reply.error) { throw $reply.error }
    $reply.result
}

# Runs any command of the commander: Invoke-Ac cm_Refresh, Invoke-Ac cm_ChangeDir 'c:\temp'
function global:Invoke-Ac([Parameter(Mandatory)][string]$Command, [string]$Parameter = '') {
    Invoke-AcRequest 'command' @{ command = $Command; parameter = $Parameter }
}

# Panel state: Path, Current, Selected (paths), Items (Name, FullPath, Size, Modified, IsDirectory, IsSelected)
function global:Get-AcPanel([ValidateSet('Active', 'Other', 'Left', 'Right')][string]$Side = 'Active') {
    Invoke-AcRequest 'panel' @{ side = $Side }
}

function global:Set-AcPath([Parameter(Mandatory)][string]$Path, [string]$Side = 'Active') {
    Invoke-AcRequest 'path' @{ side = $Side; path = $Path }
}

# Marks exactly the given names, or adds them with -Add
function global:Select-AcItem([Parameter(Mandatory)][string[]]$Name, [string]$Side = 'Active', [switch]$Add) {
    Invoke-AcRequest 'select' @{ side = $Side; names = @($Name); add = [bool]$Add }
}

function global:Show-AcMessage([Parameter(Mandatory)][string]$Text, [string]$Title = 'Script') {
    Invoke-AcRequest 'message' @{ text = $Text; title = $Title }
}

# True when the user confirms
function global:Confirm-Ac([Parameter(Mandatory)][string]$Text, [string]$Title = 'Script') {
    Invoke-AcRequest 'confirm' @{ text = $Text; title = $Title }
}

# The entered text, or nothing when cancelled
function global:Read-AcInput([Parameter(Mandatory)][string]$Prompt, [string]$Default = '', [string]$Title = 'Script') {
    Invoke-AcRequest 'input' @{ prompt = $Prompt; default = $Default; title = $Title }
}

$exit = 0
try {
    $parsed = $env:ALESTE_ARGS | ConvertFrom-Json
    [string[]]$scriptArguments = @($parsed | ForEach-Object { $_ })
    & $env:ALESTE_SCRIPT @scriptArguments
}
catch {
    [Console]::Error.WriteLine("$($_.Exception.Message)")
    if ($_.InvocationInfo.PositionMessage) { [Console]::Error.WriteLine($_.InvocationInfo.PositionMessage) }
    $exit = 1
}
finally {
    $global:AcPipe.Dispose()
}
exit $exit
