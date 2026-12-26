# Only construct and inspect shell links in a private test folder. Never launch them.
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot '..\Install-RoviaSignIn.ps1'
$ast = [Management.Automation.Language.Parser]::ParseFile($source, [ref]$null, [ref]$null)
foreach ($fn in $ast.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst]}, $false)) {
    if ($fn.Name -in 'Set-ManagementShortcut','Replace-RoviaShortcut') {
        . ([scriptblock]::Create($fn.Extent.Text))
    }
}
$shell = New-Object -ComObject WScript.Shell
$root = Join-Path ([IO.Path]::GetTempPath()) ('Rovia Management ' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($root)
$ps = "$PSHOME\powershell.exe"
$app = "$root\15.3.1"
$path = "$root\Rovia - Manage.lnk"
$oldArgs = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}\Request-Rovia.ps1" -Action ' -f $root
try {
    $original = $shell.CreateShortcut($path)
    $original.TargetPath = $ps
    $original.Arguments = $oldArgs + 'Rollback'
    $original.Save()
    $before = (Get-FileHash -LiteralPath $path).Hash
    $blocked = $false
    try { Set-ManagementShortcut $path } catch { $blocked = $_.Exception.Message -match 'Unrelated shortcut' }
    if (!$blocked -or (Get-FileHash -LiteralPath $path).Hash -ne $before) { throw 'Unexpected shortcut overwritten' }
    $original.Arguments = $oldArgs + 'Open'
    $original.Save()
    foreach ($case in 'upgrade','repeat','new') {
        if ($case -eq 'new') { [IO.File]::Delete($path) }
        Set-ManagementShortcut $path
        $link = $shell.CreateShortcut($path)
        $expected = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}\Start-RoviaPrimary.ps1" -Action Open' -f $root
        if ($link.TargetPath -ne $ps -or $link.Arguments -cne $expected -or $link.WindowStyle -ne 1 -or
            $link.WorkingDirectory -ne $root -or !([BitConverter]::ToUInt32([IO.File]::ReadAllBytes($path),20) -band 0x2000)) {
            throw "Management shortcut mismatch: $case"
        }
    }
    'Management link checks passed.'
} finally {
    [IO.File]::Delete($path)
    [IO.Directory]::Delete($root)
}
