$ErrorActionPreference = 'Stop'
$PSModuleAutoLoadingPreference = 'None'
Import-Module Microsoft.PowerShell.Utility
. "$PSScriptRoot\..\..\src\adblock\Policy.ps1"

# DnsClient modülünü yükleme. Sahte kurallar sadece bu süreçte yaşar.
$rules = @()
$failAfterWrite = $false
$inactive = $false
$count = 0
function Get-DnsClientNrptRule { $script:rules }
function Get-DnsClientNrptPolicy([switch]$Effective) { if (!$script:inactive) { $script:rules } }
function Clear-DnsClientCache {}
function Add-DnsClientNrptRule($Namespace, $DisplayName, $Comment, $NameServers) {
    $script:rules += [pscustomobject]@{
        Name = [guid]::NewGuid().ToString()
        Namespace = $Namespace
        NameServers = $NameServers
        DisplayName = $DisplayName
        Comment = $Comment
    }
    if ($script:failAfterWrite) { throw 'Kesinti' }
}
function Remove-DnsClientNrptRule($Name, [switch]$Force) {
    $script:rules = @($script:rules | Where-Object { $_.Name -ne $Name })
}
function Assert-Result($Ok, $Description) {
    if (!$Ok) { throw $Description }
    $script:count++
    Write-Output "  [OK] $Description"
}
function Assert-Failure([scriptblock]$Action, $Description) {
    $failed = $false
    try { & $Action } catch { $failed = $true }
    Assert-Result $failed $Description
}

$blocked = 'ads.test,.ads.test'
$allowed = 'static.ads.test,.static.ads.test'
Add-AdBlockPolicy $blocked $allowed
Assert-Result ($rules.Count -eq 2 -and !$rules[0].NameServers -and $rules[1].NameServers -eq '127.0.0.1') 'Engel ve izin ayrımı'
# Sonraki süreç yalnızca kalıcı kural bilgisini görür.
. "$PSScriptRoot\..\..\src\adblock\Policy.ps1"
Restore-AdBlock
Restore-AdBlock
Assert-Result ($rules.Count -eq 0) 'Yeniden açılışta temizleme ve ikinci kez geri alma'
$failAfterWrite = $true
Assert-Failure { Add-AdBlockPolicy $blocked '' } 'Yazma sonrası kesinti'
Assert-Result ($rules.Count -eq 0) 'Yarım işlem geri alındı'
$failAfterWrite = $false
$inactive = $true
Assert-Failure { Add-AdBlockPolicy $blocked '' } 'Etkinleşmeyen kural reddedildi'
Assert-Result ($rules.Count -eq 0) 'Etkinleşmeyen kural kaldırıldı'
$inactive = $false
Add-AdBlockPolicy $blocked ''
$rules[0].NameServers = '192.0.2.1'
Assert-Failure { Restore-AdBlock } 'Elle değiştirilen kural bildirildi'
Assert-Result ($rules.Count -eq 1 -and $rules[0].NameServers -eq '192.0.2.1') 'Elle değiştirilen kural korundu'
$rules[0].Comment = 'Başka uygulama'
Assert-Failure { Add-AdBlockPolicy $blocked '' } 'Var olan ilkeyle çakışma'
Restore-AdBlock
Assert-Result ($rules.Count -eq 1) 'Aynı başlıklı yabancı kural korundu'
Write-Output "İlke testleri geçti: $count"
