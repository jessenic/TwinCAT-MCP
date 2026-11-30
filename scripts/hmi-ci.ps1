<#
.SYNOPSIS
  Validates, compiles and renders a TwinCAT HMI (TE2000) project without an IDE, by driving the TwinCAT MCP server
  over stdio. Meant for CI agents and pre-commit checks; see docs/ci/hmi-ci.sample.yml and docs/AUTOMATION.md.

.DESCRIPTION
  1. restore_hmi_packages (nuget.exe from the TE2000 install or -NuGet, local feeds only; skipped when restored)
  2. validate_hmi_project: fails the run on any error
  3. TypeScript: tsc --noEmit from the project's Microsoft.TypeScript.MSBuild package with node (Visual Studio's
     MSBuild\Microsoft\VisualStudio\NodeJs or PATH); skipped when the project has no tsconfig.json
  4. start_hmi_scratch_server (a private copy, ADS runtimes disabled) and screenshot_hmi_page for each -Page
     (runtime look), PNGs and findings into -OutDir; skipped with a warning when the machine has no TF2000 license
     for a standalone server (HTTP 460), unless -RequireRender
  5. stop_hmi_scratch_server (always), which deletes the copy

  The script never opens an XAE, never writes the project and never talks to a PLC.

.EXAMPLE
  ./scripts/hmi-ci.ps1 -Server ./TwinCatMcp.Server.exe -Project ./HMI/HMI.hmiproj -Page Desktop.view,Pages/Motors.content -OutDir ./hmi-ci
#>
param(
    [Parameter(Mandatory)][string]$Server,
    [Parameter(Mandatory)][string]$Project,
    [string[]]$Page = @(),
    [string]$OutDir = (Join-Path (Get-Location) 'hmi-ci'),
    [string]$NuGet = '',
    [string[]]$Source = @(),
    [switch]$RequireRender,
    [int]$TimeoutSec = 600
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $OutDir | Out-Null
$failures = New-Object System.Collections.Generic.List[string]

$psi = [Diagnostics.ProcessStartInfo]::new((Resolve-Path $Server).Path)
$psi.UseShellExecute = $false; $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
$psi.WorkingDirectory = Split-Path (Resolve-Path $Project).Path
$mcp = [Diagnostics.Process]::Start($psi)
$null = $mcp.StandardError.ReadToEndAsync()
$script:id = 0

function Invoke-Mcp([string]$Method, $Params) {
    $script:id++
    $mcp.StandardInput.WriteLine((@{ jsonrpc = '2.0'; id = $script:id; method = $Method; params = $Params } | ConvertTo-Json -Compress -Depth 20))
    $mcp.StandardInput.Flush()
    while ($true) {
        $line = $mcp.StandardOutput.ReadLineAsync()
        if (-not $line.Wait($TimeoutSec * 1000)) { throw "MCP call $Method timed out" }
        $response = $line.Result | ConvertFrom-Json
        if ($response.id -eq $script:id) { return $response }
    }
}

function Invoke-Tool([string]$Name, [hashtable]$Arguments) {
    $response = Invoke-Mcp 'tools/call' @{ name = $Name; arguments = $Arguments }
    if ($response.error) { throw "$Name failed: $($response.error.message)" }
    $text = ($response.result.content | Where-Object type -eq 'text' | ForEach-Object text) -join "`n"
    if ($response.result.isError) { throw "$Name failed: $text" }
    return [pscustomobject]@{ Json = ($text | ConvertFrom-Json); Content = $response.result.content }
}

$scratch = $null
try {
    $null = Invoke-Mcp 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'hmi-ci'; version = '1' } }
    $mcp.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}'); $mcp.StandardInput.Flush()

    # 1. packages
    $restoreArgs = @{ project = $Project; dryRun = $false }
    if ($NuGet) { $restoreArgs.nugetPath = $NuGet }
    if ($Source.Count -gt 0) { $restoreArgs.sources = $Source }
    $restore = (Invoke-Tool 'restore_hmi_packages' $restoreArgs).Json
    Write-Host "restore: $(if ($restore.Reason) { $restore.Reason } else { "exit $($restore.ExitCode)" })"
    if ($restore.StillMissing) { $failures.Add("packages not restored: $($restore.StillMissing -join ', ')") }

    # 2. validation
    $validation = (Invoke-Tool 'validate_hmi_project' @{ project = $Project }).Json
    $validation | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $OutDir 'validation.json')
    Write-Host "validate: $($validation.Errors) error(s), $($validation.Warnings) warning(s)"
    if ($validation.Errors -gt 0) { $failures.Add("validate_hmi_project reported $($validation.Errors) error(s)") }

    # 3. TypeScript
    $hmiDir = Split-Path (Resolve-Path $Project).Path
    if ((Get-Item (Resolve-Path $Project)).PSIsContainer) { $hmiDir = (Resolve-Path $Project).Path }
    if (Test-Path (Join-Path $hmiDir 'tsconfig.json')) {
        $tsc = Get-ChildItem -Path (Join-Path $hmiDir '..'), (Join-Path $hmiDir '..\..') -Filter tsc.js -Recurse -ErrorAction SilentlyContinue |
            Where-Object FullName -match 'Microsoft\.TypeScript\.MSBuild\.[^\\]+\\tools\\tsc\\tsc\.js$' | Select-Object -First 1
        $node = Get-ChildItem "${env:ProgramFiles}\Microsoft Visual Studio\*\*\MSBuild\Microsoft\VisualStudio\NodeJs\node.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
        $nodePath = if ($node) { $node.FullName } else { (Get-Command node -ErrorAction SilentlyContinue).Source }
        if ($tsc -and $nodePath) {
            $out = & $nodePath $tsc.FullName -p $hmiDir --noEmit 2>&1
            $out | Set-Content (Join-Path $OutDir 'tsc.txt')
            Write-Host "tsc: exit $LASTEXITCODE"
            if ($LASTEXITCODE -ne 0) { $failures.Add("tsc reported errors (tsc.txt)") }
        } else {
            Write-Warning 'tsc: TypeScript package or node not found; scripts were not compiled.'
        }
    }

    # 4. render
    if ($Page.Count -gt 0) {
        $start = (Invoke-Tool 'start_hmi_scratch_server' @{ project = $Project; noPlc = $true }).Json
        if ($start.Copy) { $scratch = $start.Copy.Id }
        if (-not $start.Started) {
            $message = if ($start.LicenseRequired) {
                "render SKIPPED (LicenseRequired): this agent has no TF2000 server license or trial, so a standalone scratch server answers HTTP 460. " +
                "License the agent, or pass -RequireRender to make this a failure. Server said: $($start.Reason)"
            } else { "scratch server: $($start.Reason)" }
            if ($RequireRender) { $failures.Add($message) } else { Write-Warning $message }
        } else {
            foreach ($p in $Page) {
                $shot = Invoke-Tool 'screenshot_hmi_page' @{ project = "scratch:$scratch"; page = $p; look = 'runtime'; annotated = $true }
                $name = ($p -replace '[^A-Za-z0-9._-]', '_')
                $shot.Json | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $OutDir "$name.json")
                $image = $shot.Content | Where-Object type -eq 'image' | Select-Object -First 1
                if ($image) { [IO.File]::WriteAllBytes((Join-Path $OutDir "$name.png"), [Convert]::FromBase64String($image.data)) }
                Write-Host "render ${p}: $(@($shot.Json.Findings).Count) finding(s), settled=$($shot.Json.Settled)"
                if ($shot.Json.BlockedWrites) { Write-Warning "$p tried to write on load: $($shot.Json.BlockedWrites -join '; ')" }
                if (-not $shot.Json.Settled) { $failures.Add("$p did not settle") }
            }
        }
    }
}
finally {
    if ($scratch) {
        # The CI copy holds no work to keep (nothing is edited in it), so it is deleted explicitly.
        try { $stop = (Invoke-Tool 'stop_hmi_scratch_server' @{ id = $scratch; deleteCopy = $true }).Json; Write-Host "stop: copy deleted=$($stop.CopyDeleted)" }
        catch { Write-Warning "stop_hmi_scratch_server failed: $_" }
    }
    $mcp.StandardInput.Close()
    if (-not $mcp.WaitForExit(15000)) { $mcp.Kill() }
}

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Error $_ -ErrorAction Continue }
    exit 1
}
Write-Host 'HMI CI passed.'
