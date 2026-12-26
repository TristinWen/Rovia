# No administrative task or saved credentials. TUN uses the standard Windows consent prompt.
param([Parameter(Mandatory)][ValidateSet('Open','Rollback','Login')][string]$Action)
if ($PSScriptRoot -ne "$env:ProgramFiles\Rovia\R15.3") { throw 'Unexpected installation' }
if ($Action -eq 'Login' -and !(Test-Path -LiteralPath "$PSScriptRoot\primary.enabled")) { return }
$arguments = '-NoProfile -NoLogo -NonInteractive -WindowStyle Hidden -File "{0}\Start-RoviaPrimary.ps1" -Action {1}' -f $PSScriptRoot,$Action
Start-Process -FilePath "$PSHOME\powershell.exe" -Verb RunAs -WindowStyle Hidden -WorkingDirectory $PSScriptRoot -ArgumentList $arguments
