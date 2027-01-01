# Bu işlevler terminale gömülür. Testte DnsClient komutları bellekte taklit edilir.
$ruleTitle = 'EtoDPX AdBlocker v1'
$ruleTitleV2 = 'EtoDPX AdBlocker v2'
$owner = 'etodpx-20c4feba-1e87-46d0-9474-970520ee7689/'

function Get-RuleStamp($Names, $Servers) {
    $value = (@($Names | Sort-Object) -join ',') + '|' + (@($Servers | Where-Object { $_ }) -join ',')
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        return $owner + [Convert]::ToBase64String($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($value)))
    } finally { $hash.Dispose() }
}

function Get-OwnedRules {
    Get-DnsClientNrptRule | Where-Object { ([string]$_.Comment).StartsWith($owner) }
}

function Test-OwnedRuleUnmodified($Rule) {
    if ($Rule.DisplayName -cne $ruleTitle -and $Rule.DisplayName -cne $ruleTitleV2) { return $false }
    if ($Rule.Comment -cne (Get-RuleStamp $Rule.Namespace $Rule.NameServers)) { return $false }
    if ($Rule.DirectAccessEnabled -or $Rule.DnsSecEnabled -or $Rule.DnsSecValidationRequired -or
        $Rule.DnsSecQueryIPsecRequired -or $Rule.DirectAccessQueryIPsecRequired) { return $false }
    return $true
}

function Restore-AdBlock {
    $changed = $false
    $removed = $false
    foreach ($rule in @(Get-OwnedRules)) {
        # Kuralın kendisi kalıcı işlem kaydıdır. Adı veya içeriği değişmişse koru.
        if (!(Test-OwnedRuleUnmodified $rule)) {
            $changed = $true
            continue
        }
        Remove-DnsClientNrptRule -Name $rule.Name -Force
        $removed = $true
    }
    if ($removed) { Clear-DnsClientCache }
    if ($changed) { throw 'Değiştirilmiş EtoDPX kuralı korundu. Windows DNS ilkelerini kontrol et.' }
    if (@(Get-OwnedRules).Count) { throw 'DNS kuralları geri alınamadı.' }
}

# Faz 2 üretim kipi: 100.000+ kuralı kayıt defterine basmak yerine yalnızca tek kök ('.')
# NRPT yakalayıcı kuralı yazar. Kurumsal alt alan kurallarına (.sirket.local vb.) dokunmaz.
function Enable-AdBlockCatchAll([string]$ServersCsv) {
    $servers = @('127.0.0.1')
    if ($ServersCsv) {
        foreach ($item in $ServersCsv.Split(',')) {
            $trimmed = $item.Trim()
            if ($trimmed -and ($servers -notcontains $trimmed)) {
                $servers += $trimmed
            }
        }
    }

    # Önceki çökmüş oturumdan kalan kendi kuralımız varsa önce güvenle temizle.
    if (@(Get-OwnedRules).Count) {
        Restore-AdBlock
    }

    # Başka bir yazılımın veya Grup İlkesinin kök ('.') kuralı varsa kesinlikle üzerine yazma.
    foreach ($existing in @(Get-DnsClientNrptRule)) {
        if (@($existing.Namespace) -contains '.') {
            throw 'Mevcut kök DNS ilkesi var. AdBlocker hiçbir kuralı değiştirmedi.'
        }
    }
    foreach ($eff in @(Get-DnsClientNrptPolicy -Effective)) {
        if (@($eff.Namespace) -contains '.') {
            throw 'Etkin kök DNS ilkesi var (Grup İlkesi veya başka uygulama). AdBlocker hiçbir kuralı değiştirmedi.'
        }
    }

    try {
        $ns = @('.')
        $stamp = Get-RuleStamp $ns $servers
        Add-DnsClientNrptRule -Namespace $ns -DisplayName $ruleTitleV2 -NameServers $servers -Comment $stamp | Out-Null

        $owned = @(Get-OwnedRules)
        if ($owned.Count -ne 1) { throw 'DNS kuralı kaydedilemedi.' }
        if (!(Test-OwnedRuleUnmodified $owned[0])) {
            throw 'DNS kuralı beklenen biçimde kaydedilemedi.'
        }

        $expectedJoined = $servers -join ','
        $effectiveRoots = @()
        foreach ($item in @(Get-DnsClientNrptPolicy -Effective)) {
            foreach ($name in @($item.Namespace)) {
                if ($name -eq '.') {
                    $effectiveRoots += (@($item.NameServers | Where-Object { $_ }) -join ',')
                }
            }
        }
        if ($effectiveRoots.Count -ne 1 -or $effectiveRoots[0] -ne $expectedJoined) {
            throw 'Yerel DNS kuralı etkinleşmedi.'
        }

        Clear-DnsClientCache
    } catch {
        Restore-AdBlock
        throw
    }
}

function Test-AdBlockCatchAll {
    $owned = @(Get-OwnedRules)
    if ($owned.Count -ne 1) { return 'MISSING' }
    $rule = $owned[0]
    if (!(Test-OwnedRuleUnmodified $rule)) { return 'TAMPERED' }

    foreach ($existing in @(Get-DnsClientNrptRule)) {
        if (!([string]$existing.Comment).StartsWith($owner) -and (@($existing.Namespace) -contains '.')) {
            return 'OVERRIDDEN'
        }
    }

    $expected = (@($rule.NameServers | Where-Object { $_ }) -join ',')
    $effectiveRoots = @()
    foreach ($item in @(Get-DnsClientNrptPolicy -Effective)) {
        foreach ($name in @($item.Namespace)) {
            if ($name -eq '.') {
                $effectiveRoots += (@($item.NameServers | Where-Object { $_ }) -join ',')
            }
        }
    }
    if ($effectiveRoots.Count -ne 1 -or $effectiveRoots[0] -ne $expected) { return 'OVERRIDDEN' }
    return 'HEALTHY'
}

# Faz 0 geriye dönük birim testi uyumluluğu için korunur.
function Add-AdBlockPolicy([string]$Blocked, [string]$Allowed) {
    if (@(Get-DnsClientNrptRule).Count -or @(Get-DnsClientNrptPolicy -Effective).Count) {
        throw 'Mevcut DNS ilkesi var. AdBlocker hiçbir kuralı değiştirmedi.'
    }
    if (!$Blocked) { throw 'Engel listesi boş.' }
    try {
        foreach ($part in @($Allowed, $Blocked)) {
            if (!$part) { continue }
            $names = $part.Split(',')
            $options = @{ Namespace = $names; DisplayName = $ruleTitle }
            if ($part -eq $Blocked) { $options.NameServers = '127.0.0.1' }
            $options.Comment = Get-RuleStamp $names $options.NameServers
            Add-DnsClientNrptRule @options | Out-Null
        }
        $owned = @(Get-OwnedRules)
        $expected = if ($Allowed) { 2 } else { 1 }
        if ($owned.Count -ne $expected) { throw 'DNS kuralı kaydedilemedi.' }
        foreach ($rule in $owned) {
            if ($rule.Comment -cne (Get-RuleStamp $rule.Namespace $rule.NameServers)) {
                throw 'DNS kuralı beklenen biçimde kaydedilemedi.'
            }
        }
        $effective = @{}
        foreach ($item in @(Get-DnsClientNrptPolicy -Effective)) {
            foreach ($name in $item.Namespace) { $effective[$name] = $item.NameServers -join ',' }
        }
        foreach ($name in $Blocked.Split(',')) {
            if ($effective[$name] -ne '127.0.0.1') { throw 'Yerel DNS kuralı etkinleşmedi.' }
        }
        if ($Allowed) {
            foreach ($name in $Allowed.Split(',')) {
                if (!$effective.ContainsKey($name) -or $effective[$name]) { throw 'İzin kuralı etkinleşmedi.' }
            }
        }
        Clear-DnsClientCache
    } catch {
        Restore-AdBlock
        throw
    }
}
