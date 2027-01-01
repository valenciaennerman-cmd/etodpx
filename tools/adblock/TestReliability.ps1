$ErrorActionPreference = 'Stop'
$PSModuleAutoLoadingPreference = 'None'
Import-Module Microsoft.PowerShell.Utility
. "$PSScriptRoot\..\..\src\adblock\Policy.ps1"

$rules = @()
$gpoRootRules = @()
$failAfterWrite = $false
$count = 0

function Get-DnsClientNrptRule { $script:rules }
function Get-DnsClientNrptPolicy([switch]$Effective) { @($script:gpoRootRules) + @($script:rules) }
function Clear-DnsClientCache {}
function Add-DnsClientNrptRule($Namespace, $DisplayName, $Comment, $NameServers) {
    $script:rules += [pscustomobject]@{
        Name = [guid]::NewGuid().ToString()
        Namespace = @($Namespace)
        NameServers = @($NameServers)
        DisplayName = $DisplayName
        Comment = $Comment
        DirectAccessEnabled = $false
        DnsSecEnabled = $false
        DnsSecValidationRequired = $false
        DnsSecQueryIPsecRequired = $false
        DirectAccessQueryIPsecRequired = $false
    }
    if ($script:failAfterWrite) { throw 'Yazma sonrası kesinti' }
}
function Remove-DnsClientNrptRule($Name, [switch]$Force) {
    $script:rules = @($script:rules | Where-Object { $_.Name -ne $Name })
}
function Assert-Ok($Cond, $Desc) {
    if (!$Cond) { throw "BAŞARISIZ: $Desc" }
    $script:count++
    Write-Output "  [OK] $Desc"
}
function Assert-Throws([scriptblock]$Act, $Desc) {
    $threw = $false
    try { & $Act } catch { $threw = $true }
    Assert-Ok $threw $Desc
}

Write-Output "`n--- Faz 2 NRPT Kök Yakalayıcı ve Güvenilirlik Simülasyonları ---"

# 1. Mevcut kurumsal split-DNS kurali (.sirket.local) varken tek kok ('.') kurali birlikte calisir ve kurumsal kurali SILMEZ!
$corpRule = [pscustomobject]@{
    Name = 'corp-guid-1'
    Namespace = @('.sirket.local')
    NameServers = @('10.20.30.53')
    DisplayName = 'Kurumsal Split DNS'
    Comment = 'IT Policy'
}
$rules = @($corpRule)

Enable-AdBlockCatchAll '127.0.0.1,1.1.1.1'
Assert-Ok ($rules.Count -eq 2) 'Kurumsal split-DNS kuralıyla birlikte tek kök NRPT kuralı eklendi'
$owned = @(Get-OwnedRules)
Assert-Ok ($owned.Count -eq 1 -and ($owned[0].Namespace -join ',') -eq '.' -and ($owned[0].NameServers -join ',') -eq '127.0.0.1,1.1.1.1') 'Birincil 127.0.0.1 ve ikincil 1.1.1.1 devretme sunucusu kaydedildi'
Assert-Ok ((Test-AdBlockCatchAll) -eq 'HEALTHY') 'Sağlık yoklaması HEALTHY döndü'

Restore-AdBlock
Assert-Ok ($rules.Count -eq 1 -and $rules[0].Name -eq 'corp-guid-1') 'Geri almada kurumsal split-DNS kuralı hiç dokunulmadan korundu'

# 2. Baska bir uygulamanin (VPN / WARP) kok '.' kurali zaten varsa hicbir sey degistirilmez!
$vpnRoot = [pscustomobject]@{
    Name = 'vpn-root-guid'
    Namespace = @('.')
    NameServers = @('10.200.0.1')
    DisplayName = 'VPN Global DNS'
    Comment = 'vpn-dns'
}
$rules = @($vpnRoot)
Assert-Throws { Enable-AdBlockCatchAll '127.0.0.1' } 'Başka uygulamanın kök (.) kuralı varken çakışma reddedildi'
Assert-Ok ($rules.Count -eq 1 -and $rules[0].Name -eq 'vpn-root-guid') 'Başka uygulamanın kök DNS kuralı korundu'

# 3. Grup Ilkesi (GPO) kok '.' kuralini eziyorsa acilis reddedilir ve kendi kuralimiz geri alinir
$rules = @()
$gpoRootRules = @([pscustomobject]@{
    Name = 'gpo-root'
    Namespace = @('.')
    NameServers = @('10.0.0.1')
    DisplayName = 'GPO Root DNS'
    Comment = 'GPO'
})
Assert-Throws { Enable-AdBlockCatchAll '127.0.0.1' } 'Grup İlkesi kök DNS etkinse açılış reddedildi'
Assert-Ok ($rules.Count -eq 0) 'GPO çakışmasında yerel kural iz bırakmadı'
$gpoRootRules = @()

# 4. Calisma sirasinda kural kurcalanirsa (TAMPERED) ve baska uygulama tarafindan ezilirse (OVERRIDDEN) dogru teshis
Enable-AdBlockCatchAll '127.0.0.1,9.9.9.9'
$gpoRootRules = @([pscustomobject]@{
    Name = 'late-gpo'
    Namespace = @('.')
    NameServers = @('10.0.0.2')
})
Assert-Ok ((Test-AdBlockCatchAll) -eq 'OVERRIDDEN') 'Sonradan devreye giren kök ilke OVERRIDDEN olarak yakalandı'
$gpoRootRules = @()
$rules[0].NameServers = @('198.51.100.53')
Assert-Ok ((Test-AdBlockCatchAll) -eq 'TAMPERED') 'Dışarıdan değiştirilen kural TAMPERED olarak yakalandı'
Assert-Throws { Restore-AdBlock } 'Dışarıdan değiştirilen v2 kuralı silinmedi ve uyarı verdi'
Assert-Ok ($rules.Count -eq 1) 'Değiştirilen kural korundu'

# 5. Yarim kalan yazma (kesinti) durumunda otomatik geri alma
$rules = @()
$failAfterWrite = $true
Assert-Throws { Enable-AdBlockCatchAll '127.0.0.1,1.1.1.1' } 'Yazma sonrası kesinti yakalandı'
Assert-Ok ($rules.Count -eq 0) 'Yarım kalan v2 kuralı otomatik temizlendi'

Write-Output "Faz 2 güvenilirlik ilke testleri geçti: $count"
