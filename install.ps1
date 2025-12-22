# Install script for MCP SSH Server on Windows

$projectName = "McpSshServer"
$configPath = "$env:APPDATA\Claude\claude_desktop_config.json"
$installDir = "$HOME\.mcp\ssh"

Write-Host "Installing MCP SSH Server..." -ForegroundColor Cyan

# 1. Create install directory
if (-not (Test-Path $installDir)) {
    New-Item -ItemType Directory -Path $installDir -Force | Out-Null
}

# 2. Publish the project
Write-Host "Building and publishing..." -ForegroundColor Gray
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o $installDir

if ($LASTEXITCODE -ne 0) {
    Write-Error "Failed to publish the project."
    exit $LASTEXITCODE
}

$exePath = Join-Path $installDir "$projectName.exe"

# 3. Update Claude Desktop configuration
Write-Host "Updating Claude Desktop configuration..." -ForegroundColor Gray

if (-not (Test-Path $configPath)) {
    $config = @{
        mcpServers = @{
            ssh = @{
                command = $exePath
                args = @()
            }
        }
    }
    $json = $config | ConvertTo-Json -Depth 10
    [System.IO.File]::WriteAllText($configPath, $json)
} else {
    $configJson = Get-Content $configPath -Raw | ConvertFrom-Json
    
    if (-not $configJson.PSObject.Properties["mcpServers"]) {
        $configJson | Add-Member -MemberType NoteProperty -Name "mcpServers" -Value @{}
    }
    
    $sshConfig = @{
        command = $exePath
        args = @()
    }

    if ($configJson.mcpServers.PSObject.Properties["ssh"]) {
        Write-Host "SSH server configuration already exists in Claude Desktop config. Updating..." -ForegroundColor Yellow
        $configJson.mcpServers.ssh = $sshConfig
    } else {
        $configJson.mcpServers | Add-Member -MemberType NoteProperty -Name "ssh" -Value $sshConfig
    }

    $json = $configJson | ConvertTo-Json -Depth 10
    [System.IO.File]::WriteAllText($configPath, $json)
}

Write-Host "Successfully installed and configured MCP SSH Server!" -ForegroundColor Green
Write-Host "Please restart Claude Desktop to apply changes." -ForegroundColor Cyan
