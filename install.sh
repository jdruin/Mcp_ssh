#!/bin/bash

# Install script for MCP SSH Server on macOS/Linux

PROJECT_NAME="McpSshServer"
INSTALL_DIR="$HOME/.mcp/ssh"

if [[ "$OSTYPE" == "darwin"* ]]; then
    # macOS
    CONFIG_PATH="$HOME/Library/Application Support/Claude/claude_desktop_config.json"
    RUNTIME="osx-arm64" # Default to Apple Silicon, can be osx-x64
    if [[ $(uname -m) == "x86_64" ]]; then
        RUNTIME="osx-x64"
    fi
else
    # Linux
    CONFIG_PATH="$HOME/.config/Claude/claude_desktop_config.json"
    RUNTIME="linux-x64"
fi

echo "Installing MCP SSH Server..."

# 1. Create install directory
mkdir -p "$INSTALL_DIR"

# 2. Publish the project
echo "Building and publishing..."
dotnet publish -c Release -r $RUNTIME --self-contained true -p:PublishSingleFile=true -o "$INSTALL_DIR"

if [ $? -ne 0 ]; then
    echo "Failed to publish the project."
    exit 1
fi

EXE_PATH="$INSTALL_DIR/$PROJECT_NAME"

# 3. Update Claude Desktop configuration
echo "Updating Claude Desktop configuration..."

if [ ! -f "$CONFIG_PATH" ]; then
    mkdir -p "$(dirname "$CONFIG_PATH")"
    echo "{\"mcpServers\": {\"ssh\": {\"command\": \"$EXE_PATH\", \"args\": []}}}" > "$CONFIG_PATH"
else
    # Use python to update JSON as it's usually available on macOS/Linux
    python3 -c "
import json
import os

config_path = os.path.expanduser('$CONFIG_PATH')
exe_path = '$EXE_PATH'

with open(config_path, 'r') as f:
    config = json.load(f)

if 'mcpServers' not in config:
    config['mcpServers'] = {}

config['mcpServers']['ssh'] = {'command': exe_path, 'args': []}

with open(config_path, 'w') as f:
    json.dump(config, f, indent=2)
"
fi

echo "Successfully installed and configured MCP SSH Server!"
echo "Please restart Claude Desktop to apply changes."
