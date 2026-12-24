#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$Server,
    [Parameter(Mandatory)][ValidateRange(1,65535)][int]$Port,
    [switch]$ForwardIpv6,
    [switch]$ClaudeOnly,
    # The local proxy is not Clash. Only its exit is verified. Requires -ClaudeOnly.
    [switch]$ExitOnly,
    [string]$ArchivePath
)

$ErrorActionPreference = 'Stop'
if (-not [Environment]::Is64BitProcess) { throw 'Use 64-bit PowerShell.' }
$address = [Net.IPAddress]::Parse($Server)
if ($address.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or
    $address.ToString() -ne $Server -or
    $Server -notmatch '^(127\.0\.0\.1$|10\.|172\.(1[6-9]|2[0-9]|3[01])\.|192\.168\.)') {
    throw 'Specify 127.0.0.1 or a trusted private IPv4 SOCKS5 server.'
}
if ($ExitOnly -and (-not $ClaudeOnly -or $Server -ne '127.0.0.1')) { throw '-ExitOnly requires -ClaudeOnly and -Server 127.0.0.1.' }
$destination = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'claude-damn\Gateway'
if (-not $PSCmdlet.ShouldProcess($destination, 'Install pinned sing-box and write gateway.json without changing routes')) { return }
if ($ClaudeOnly) {
    if ($Server -eq '127.0.0.1' -and $Port -in 37429, 37430, 37431) { throw "Port $Port is reserved for the Claude gateway." }
    [IO.Directory]::CreateDirectory($destination) | Out-Null
    $profile = @{ Server = $Server; Port = $Port; ForwardIpv6 = [bool]$ForwardIpv6; ExitOnly = [bool]$ExitOnly } | ConvertTo-Json
    [IO.File]::WriteAllText((Join-Path $destination 'gateway.json'), $profile, [Text.UTF8Encoding]::new($false))
    Write-Output "Configured Claude-only SOCKS5 upstream. Use gateway-start --claude-only to activate."
    return
}
$package = 'sing-box-1.14.10-windows-amd64'
$archiveHash = 'D7511909646E200C4E37CA518755D9C111D890EB41DB7314E88C92C5F8005A77'
$engineHash = '60B7336156E510111D69EBE58A82D3CEF4F96450EE1C4AA65927BD2C4BF4F663'
$download = $null
try {
    if (-not $ArchivePath) {
        $download = [IO.Path]::GetTempFileName()
        Invoke-WebRequest -UseBasicParsing -Uri "https://github.com/SagerNet/sing-box/releases/download/v1.14.10/$package.zip" -OutFile $download
        $ArchivePath = $download
    }
    Add-Type -AssemblyName System.IO.Compression
    $inputStream = [IO.File]::OpenRead((Resolve-Path -LiteralPath $ArchivePath).ProviderPath)
    try {
        if ((Get-FileHash -InputStream $inputStream -Algorithm SHA256).Hash -ne $archiveHash) {
            throw 'The release archive checksum does not match.'
        }
        $inputStream.Position = 0
        $archive = [IO.Compression.ZipArchive]::new($inputStream, [IO.Compression.ZipArchiveMode]::Read)
        try {
            $entry = $archive.GetEntry("$package/sing-box.exe")
            if (-not $entry) { throw 'Missing engine.' }
            [IO.Directory]::CreateDirectory($destination) | Out-Null
            $exe = Join-Path $destination 'sing-box.exe'
            if (-not (Test-Path -LiteralPath $exe)) {
                $outputStream = [IO.File]::Open($exe, 'CreateNew', 'Write', 'None')
                try {
                    $source = $entry.Open()
                    try { $source.CopyTo($outputStream) } finally { $source.Dispose() }
                } finally { $outputStream.Dispose() }
            }
            if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -ne $engineHash) {
                throw 'Unexpected engine file. Inspect it before replacing it.'
            }
        } finally { $archive.Dispose() }
    } finally { $inputStream.Dispose() }

    $profile = @{ Server = $Server; Port = $Port; ForwardIpv6 = [bool]$ForwardIpv6 } | ConvertTo-Json
    [IO.File]::WriteAllText((Join-Path $destination 'gateway.json'), $profile, [Text.UTF8Encoding]::new($false))
    Write-Output "Installed in $destination. No routes changed. Use gateway-start --system-tun to activate."
} finally {
    if ($download) { Remove-Item -LiteralPath $download -ErrorAction SilentlyContinue }
}
