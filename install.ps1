# Installs what build.ps1 produced, for the current Windows user. No administrator rights needed.
# Run it in your own PowerShell window. Use -Uninstall to remove it.
param([switch]$Uninstall)
$ErrorActionPreference = 'Stop'
$plugin = Join-Path $env:APPDATA 'Autodesk\ApplicationPlugins\NavisworksMcp.bundle'
$server = Join-Path $env:USERPROFILE 'navisworks-mcp-server'

if (Get-Process Roamer -ErrorAction SilentlyContinue) { throw 'Save your work and close Navisworks first, then run this again.' }
if (Get-Process navisworks-mcp -ErrorAction SilentlyContinue) { throw 'The MCP server is in use. Close Claude first, then run this again.' }
foreach ($old in $plugin, $server) { if (Test-Path $old) { Remove-Item $old -Recurse -Force } }
if ($Uninstall) { Write-Host 'Removed. Also delete the navisworks entry from your Claude configuration.'; return }

$dist = Join-Path $PSScriptRoot 'dist'
if (-not (Test-Path "$dist\NavisworksMcp.bundle\PackageContents.xml")) { throw 'Run build.ps1 first.' }
New-Item -ItemType Directory -Force (Split-Path $plugin) | Out-Null
Copy-Item "$dist\NavisworksMcp.bundle" $plugin -Recurse
Copy-Item "$dist\server" $server -Recurse
Get-ChildItem $plugin, $server -Recurse -File | Unblock-File

$exe = Join-Path $server 'navisworks-mcp.exe'
Write-Host "Installed.`n`nClaude Code:`n  claude mcp add --scope user navisworks -- `"$exe`"`n`nClaude Desktop, in claude_desktop_config.json:"
@{ mcpServers = @{ navisworks = @{ command = $exe } } } | ConvertTo-Json -Depth 5
Write-Host "`nThen start Navisworks, open a project, restart Claude and ask: Is Navisworks connected?"
