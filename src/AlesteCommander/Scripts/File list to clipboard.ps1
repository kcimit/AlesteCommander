# name: File list with sizes to clipboard
# description: Example script: copies name, size and date of the selected files as a table
$panel = Get-AcPanel
$rows = $panel.Items | Where-Object { $panel.Selected -contains $_.FullPath }
$rows | ForEach-Object { "{0}`t{1}`t{2}" -f $_.Name, $_.Size, $_.Modified } | Set-Clipboard
Write-Output "$(@($rows).Count) lines copied"
