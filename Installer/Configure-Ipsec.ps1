# Invoked only by the elevated bridge/service, JSON on standard input.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$rule = 'IscsiBridge-IPsec-38A40C29'
$allow = 'IscsiBridge-Encrypted-Inbound-38A40C29'
$auth = 'IscsiBridge-Phase1-38A40C29'
$crypto = 'IscsiBridge-QuickMode-38A40C29'
try {
    $c = [Console]::In.ReadToEnd() | ConvertFrom-Json
    Import-Module NetSecurity
    Get-NetFirewallRule -PolicyStore PersistentStore | Where-Object Name -eq $allow | Remove-NetFirewallRule
    Get-NetIPsecRule -PolicyStore PersistentStore | Where-Object Name -eq $rule | Remove-NetIPsecRule
    Get-NetIPsecPhase1AuthSet -PolicyStore PersistentStore | Where-Object Name -eq $auth | Remove-NetIPsecPhase1AuthSet
    Get-NetIPsecQuickModeCryptoSet -PolicyStore PersistentStore | Where-Object Name -eq $crypto | Remove-NetIPsecQuickModeCryptoSet
    if ($c.mode -eq 'Off' -or @($c.remote).Count -eq 0) { exit 0 }
    $local = if ($c.local -eq '*') { @('Any') } else { @($c.local -split ',') }
    $remote = @($c.remote | ForEach-Object { if ($_ -eq '*') { 'Any' } else { $_ } })
    $profiles = if ($c.publicProfile) { 'Any' } else { @('Domain','Private') }
    $proposals = @(
        (New-NetIPsecQuickModeCryptoProposal -Encapsulation ESP -Encryption AES256 -ESPHash SHA256),
        (New-NetIPsecQuickModeCryptoProposal -Encapsulation ESP -Encryption AES128 -ESPHash SHA1)
    )
    $qm = New-NetIPsecQuickModeCryptoSet -PolicyStore PersistentStore -Name $crypto -DisplayName $crypto -Proposal $proposals
    $params = @{
        PolicyStore='PersistentStore'; Name=$rule; DisplayName=$rule; Mode='Transport'
        InboundSecurity='Require'; OutboundSecurity='Require'; Protocol='TCP'
        LocalPort=[string]$c.port; LocalAddress=$local; RemoteAddress=$remote
        Profile=$profiles; QuickModeCryptoSet=$qm.Name
    }
    if ($c.mode -eq 'Psk') {
        $proposal = New-NetIPsecAuthProposal -Machine -PreSharedKey $c.key
        $phase = New-NetIPsecPhase1AuthSet -PolicyStore PersistentStore -Name $auth -DisplayName $auth -Proposal $proposal
        $params.Phase1AuthSet=$phase.Name
        $params.KeyModule='IKEv1'
    } elseif ($c.mode -ne 'SystemPolicy') { throw 'Invalid IPsec mode' }
    New-NetIPsecRule @params | Out-Null
    New-NetFirewallRule -PolicyStore PersistentStore -Name $allow -DisplayName $allow -Direction Inbound -Action Allow -Enabled True -Profile $profiles -Program $c.program -Protocol TCP -LocalPort $c.port -LocalAddress $local -RemoteAddress $remote -Authentication Required -Encryption Required | Out-Null
    exit 0
} catch {
    # Do not emit exception text or the PSK.
    [Console]::Error.WriteLine('IPsec policy configuration failed.')
    exit 1
}
