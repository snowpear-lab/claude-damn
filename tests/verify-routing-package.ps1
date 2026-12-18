param(
    [Parameter(Mandatory)][string]$PublishDir,
    [string]$InstallId = 'claude-damn'
)

$ErrorActionPreference = 'Stop'
$cli = Join-Path $PublishDir "$InstallId.Cli.exe"
$helpText = & $cli --help
if ($LASTEXITCODE) { throw 'Packaged CLI failed to start.' }
foreach ($name in @('routing-preview','routing-scope','routing-simulate','routing-acceptance','network-history','claude-routing')) {
    if (-not ($helpText -match [regex]::Escape($name))) { throw "Missing CLI command $name" }
}

$sample = Join-Path ([IO.Path]::GetTempPath()) ('claude-damn-routing-' + [guid]::NewGuid().ToString('N') + '.json')
function Test-ClaudeDamnRoutingCommand([string]$Command, [object]$Payload, [int]$ExpectedCode) {
    [IO.File]::WriteAllText($sample, ($Payload | ConvertTo-Json -Depth 8 -Compress))
    $result = & $cli $Command $sample
    if ($LASTEXITCODE -ne $ExpectedCode) {
        throw "$Command returned $LASTEXITCODE instead of $ExpectedCode. $result"
    }
    Write-Host "Verified $Command exit $ExpectedCode"
}

try {
    $run = @{
        ClientComplete = $true
        GatewayComplete = $true
        ReceiverComplete = $true
        AlternateComplete = $true
        OtherAppsUnaffected = $true
        ManualRecovery = $true
        Attempts = @()
        Observations = @()
    }
    $scenarios = 'first short long upload download redirect unknown cdn ip loopback dns ipv4 ipv6 udp switch tun-loss adapter resume controller-loss recovery'
    foreach ($scenario in $scenarios.Split(' ')) {
        $expected = if ($scenario -in @('ipv6','udp')) { 'blocked' } else { 'A' }
        $run.Attempts += @{
            Id = $scenario
            Scenario = $scenario
            Expected = $expected
            Start = '2026-12-13T00:00:00Z'
            End = '2026-12-13T00:00:05Z'
        }
        $run.Observations += @{ Id=$scenario; Source='client'; Result='attempt'; Time='2026-12-13T00:00:01Z' }
        $run.Observations += @{ Id=$scenario; Source='gateway'; Result=$expected; Time='2026-12-13T00:00:02Z' }
        if ($expected -eq 'A') {
            $run.Observations += @{ Id=$scenario; Source='receiver'; Result='A'; Time='2026-12-13T00:00:03Z' }
        }
        if ($scenario -eq 'first') { Test-ClaudeDamnRoutingCommand 'routing-acceptance' $run 2 }
    }
    Test-ClaudeDamnRoutingCommand 'routing-acceptance' $run 0
    $run.Observations += @{ Id=''; Source='alternate'; Result='B'; Time='2026-12-13T00:00:03Z' }
    Test-ClaudeDamnRoutingCommand 'routing-acceptance' $run 1
    Test-ClaudeDamnRoutingCommand 'routing-simulate' @{ mode='tunnel' } 2
    Test-ClaudeDamnRoutingCommand 'routing-simulate' @{
        mode='rule'
        rules=@(@{ type='Domain'; payload='assets.claudemcpcontent.com'; proxy='DIRECT' })
    } 1
    Test-ClaudeDamnRoutingCommand 'routing-simulate' @{ mode='global'; proxies=@{ GLOBAL=@{ type='WireGuard' } } } 0
}
finally {
    if (Test-Path -LiteralPath $sample -PathType Leaf) { Remove-Item -LiteralPath $sample -Force }
}
