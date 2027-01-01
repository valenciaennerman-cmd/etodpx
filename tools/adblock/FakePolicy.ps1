# Test derlemesinde gerçek ilke betiğinin yerine gömülür. Windows'a dokunmaz.
function Add-AdBlockPolicy([string]$Blocked, [string]$Allowed) {
    if ($Blocked -ne 'annoy.test,.annoy.test' -or $Allowed -ne 'ok.annoy.test,.ok.annoy.test') {
        throw 'Beklenmeyen liste'
    }
}
function Restore-AdBlock { }
