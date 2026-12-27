# Imported only from the installed administrator-owned package.
function Get-RoviaTaskName {
    'Rovia TUN - ' + [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
}
function Get-RoviaLaunchArguments([string]$AppPath) {
    '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}\scripts\Start-RoviaHost.ps1"' -f $AppPath
}
function Get-RoviaTrayArguments([string]$AppPath) {
    '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}\scripts\Start-RoviaTray.ps1"' -f $AppPath
}
function ConvertTo-RoviaSid([string]$Account) {
    if ($Account -match '^S-1-[0-9-]+$') { return $Account }
    return [Security.Principal.NTAccount]::new($Account).Translate([Security.Principal.SecurityIdentifier]).Value
}
function Test-RoviaTaskDefinition($Definition, [string]$AppPath, [string]$Sid) {
    $actions = @($Definition.Actions)
    $triggers = @($Definition.Triggers)
    if ($actions.Count -ne 1 -or $triggers.Count -ne 1) { return $false }
    $t = $triggers[0]
    $a = $actions[0]
    $p = $Definition.Principal
    return ($a.Execute -eq "$PSHOME\powershell.exe" -and $a.Arguments -ceq (Get-RoviaLaunchArguments $AppPath) -and
        $a.WorkingDirectory -eq $AppPath -and $t.CimClass.CimClassName -eq 'MSFT_TaskLogonTrigger' -and
        (ConvertTo-RoviaSid $t.UserId) -eq $Sid -and (ConvertTo-RoviaSid $p.UserId) -eq $Sid -and
        $p.LogonType -eq 'Interactive' -and $p.RunLevel -eq 'Highest' -and
        !$Definition.Settings.DisallowStartIfOnBatteries -and !$Definition.Settings.StopIfGoingOnBatteries -and
        $Definition.Settings.MultipleInstances -eq 'IgnoreNew' -and $Definition.Settings.ExecutionTimeLimit -eq 'PT0S')
}
function Register-RoviaLogon([string]$AppPath) {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $name = Get-RoviaTaskName
    if (Get-ScheduledTask -TaskName $name -TaskPath '\' -ErrorAction SilentlyContinue) { throw 'Existing login task' }
    $action = New-ScheduledTaskAction -Execute "$PSHOME\powershell.exe" -Argument (Get-RoviaLaunchArguments $AppPath) -WorkingDirectory $AppPath
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $id.Name
    $principal = New-ScheduledTaskPrincipal -UserId $id.User.Value -LogonType Interactive -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero)
    $task = Register-ScheduledTask -TaskName $name -TaskPath '\' -Principal $principal -Trigger $trigger -Action $action -Settings $settings -Description 'Rovia: start the verified TUN and loopback proxy for this signed-in user.'
    try {
        $current = Get-ScheduledTask -TaskName $name -TaskPath '\' -ErrorAction Stop
        if (!(Test-RoviaTaskDefinition $current $AppPath $id.User.Value)) { throw 'Unexpected task configuration' }
    } catch {
        Unregister-ScheduledTask -InputObject $task -Confirm:$false
        throw
    }
}
function Disable-RoviaLogon([string]$AppPath) {
    $task = Get-ScheduledTask -TaskName (Get-RoviaTaskName) -TaskPath '\' -ErrorAction SilentlyContinue
    if ($task -and (Test-RoviaTaskDefinition $task $AppPath ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value))) {
        $null = Disable-ScheduledTask -InputObject $task
    }
}
function Test-RoviaAutomaticSignIn {
    # Running an old task or shortcut is not consent. The opt-in belongs to one account.
    $flag = "$root\auto-connect.enabled"
    if (![IO.File]::Exists("$root\primary.enabled") -or ![IO.File]::Exists("$root\sign-in.enabled") -or
        ![IO.File]::Exists($flag)) { return $false }
    try {
        if ([IO.File]::GetAttributes($flag) -band [IO.FileAttributes]::ReparsePoint) { return $false }
        $owner = (Get-Acl -LiteralPath $flag).GetOwner([Security.Principal.SecurityIdentifier]).Value
        return ($owner -in 'S-1-5-18','S-1-5-32-544' -and
            [string]::Equals([IO.File]::ReadAllText($flag), $sid, [StringComparison]::Ordinal))
    } catch { return $false }
}
