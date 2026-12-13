$ErrorActionPreference = 'Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    foreach ($file in @('verify-routing.ps1', 'verify-routing-package.ps1', 'measure-guardian.ps1')) {
        $errorsFound = $null
        [void][System.Management.Automation.Language.Parser]::ParseFile(
            (Join-Path $PSScriptRoot $file), [ref]$null, [ref]$errorsFound)
        if ($errorsFound) { throw "Script parse failed for $file. $errorsFound" }
    }
    $project = 'tests/ClaudeDesktopGuardian.Tests.csproj'
    dotnet build $project -c Release -v:q
    if ($LASTEXITCODE) { throw 'Release build failed' }
    dotnet run --project $project -c Release --no-build -- --routing
    if ($LASTEXITCODE) { throw 'Routing tests failed' }
    dotnet run --project $project -c Release --no-build
    if ($LASTEXITCODE) { throw 'Regression tests failed' }
    dotnet build src/ClaudeDesktopGuardian.Cli/ClaudeDesktopGuardian.Cli.csproj -c Release -v:q
    if ($LASTEXITCODE) { throw 'CLI build failed' }
    git diff --check
    if ($LASTEXITCODE) { throw 'Whitespace check failed' }
}
finally {
    Pop-Location
}
