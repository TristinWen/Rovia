# Only construct and inspect shell links in a private test folder. Never launch them.
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot '..\Install-RoviaSignIn.ps1'
$ast = [Management.Automation.Language.Parser]::ParseFile($source, [ref]$null, [ref]$null)
foreach ($fn in $ast.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst]}, $false)) {
    if ($fn.Name -in 'Set-ManagementShortcut','Replace-RoviaShortcut','Set-ManagementDesktop') {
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
    $helper = Join-Path $PSScriptRoot '..\Open-RoviaManagement.ps1'
    foreach ($case in 'migrate','repeat') {
        Set-ManagementDesktop $path $helper $root
        $link = $shell.CreateShortcut($path)
        if ($link.TargetPath -ne $ps -or $link.Arguments -notlike '*\Open-RoviaManagement.ps1"' -or
            ([IO.File]::ReadAllBytes($path)[0x15] -band 32)) { throw "Elevated desktop helper: $case" }
    }
    $code = [Management.Automation.Language.Parser]::ParseFile($helper, [ref]$null, [ref]$null)
    foreach ($fn in $code.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst]}, $false)) {
        if ($fn.Name -in 'Get-ManagementSignal','Show-ExistingManagement','New-ManagementStart') {
            . ([scriptblock]::Create($fn.Extent.Text))
        }
    }
    $start = New-ManagementStart $root
    if ($start.FileName -ne $ps -or $start.Arguments -cne $expected -or $start.WorkingDirectory -ne $root -or
        !$start.UseShellExecute -or $start.Verb -ne 'runas') { throw 'Invalid first launch settings' }
    $signalName = Get-ManagementSignal $root
    if (!$signalName.StartsWith('Local\Rovia.Desktop.Admin.') -or $signalName -cne (Get-ManagementSignal ($root.ToUpperInvariant() + '\'))) {
        throw 'Activation signal not scoped to the admin window'
    }
    if (Show-ExistingManagement $signalName) { throw 'Unexpected management signal' }
    $testSignal = [Threading.EventWaitHandle]::new($false, 'AutoReset', $signalName)
    try {
        if (!(Show-ExistingManagement $signalName) -or !$testSignal.WaitOne(1000)) { throw 'Window was not signaled' }
    } finally { $testSignal.Dispose() }
    'Management link and activation checks passed.'
} finally {
    [IO.File]::Delete($path)
    [IO.File]::Delete("$root\Open-RoviaManagement.ps1")
    [IO.Directory]::Delete($root)
}
