# MCP SSH Server

A Model Context Protocol (MCP) server that provides SSH capabilities, allowing Claude to connect to and execute commands on remote machines securely.

## Features

- **SSH Connection Management**: Connect to remote machines using password or key-based authentication
- **Remote Command Execution**: Execute commands on connected SSH sessions
- **File Transfer**: Upload and download files using SCP (Secure Copy Protocol)
- **Local File System Access**: Browse, read, and manage local files and directories for easy file transfer
- **Multiple Connections**: Manage multiple simultaneous SSH connections
- **Session Management**: List and disconnect active SSH sessions

## Prerequisites

- .NET 8.0 SDK or later
- Access to remote machines with SSH enabled
- SSH credentials (password or private key)

## Installation

### Building from Source

1. Clone the repository:
```bash
git clone <repository-url>
cd Mcp_ssh
```

2. Restore dependencies and build:
```bash
dotnet restore
dotnet build
```

3. Run the server:
```bash
dotnet run
```

### Publishing

To create a standalone executable:

```bash
dotnet publish -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true
```

Replace `linux-x64` with your target platform:
- `win-x64` for Windows
- `osx-x64` for macOS (Intel)
- `osx-arm64` for macOS (Apple Silicon)

## Automatic Installation

The easiest way to install the MCP SSH server and configure it for Claude Desktop is to use the provided installation scripts.

### Windows

Run the following in PowerShell:

```powershell
.\install.ps1
```

### macOS / Linux

Run the following in your terminal:

```bash
chmod +x install.sh
./install.sh
```

## Manual Configuration with Claude Desktop

Add the following to your Claude Desktop configuration file:

### macOS
Edit `~/Library/Application Support/Claude/claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "ssh": {
      "command": "dotnet",
      "args": ["run", "--project", "/path/to/Mcp_ssh/McpSshServer.csproj"]
    }
  }
}
```

Or if using a published binary:

```json
{
  "mcpServers": {
    "ssh": {
      "command": "/path/to/published/McpSshServer",
      "args": []
    }
  }
}
```

### Windows
Edit `%APPDATA%\Claude\claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "ssh": {
      "command": "dotnet.exe",
      "args": ["run", "--project", "C:\\path\\to\\Mcp_ssh\\McpSshServer.csproj"]
    }
  }
}
```

## Available Tools

### 1. ssh_connect

Connect to a remote machine via SSH.

**Parameters:**
- `host` (required): Hostname or IP address
- `username` (required): SSH username
- `port` (optional): SSH port (default: 22)
- `password` (optional): Password for authentication
- `private_key_path` (optional): Path to private key file for key-based authentication
- `private_key_passphrase` (optional): Passphrase for encrypted private key

**Example:**
```json
{
  "host": "example.com",
  "username": "user",
  "password": "secret"
}
```

**Returns:** Connection ID for use in subsequent commands

### 2. ssh_execute

Execute a command on a connected SSH session.

**Parameters:**
- `connection_id` (required): Connection ID from ssh_connect
- `command` (required): Command to execute
- `timeout_seconds` (optional): Command timeout in seconds (default: 30)

**Example:**
```json
{
  "connection_id": "user@example.com:22",
  "command": "ls -la /home/user"
}
```

**Returns:** Command output (stdout), stderr, and exit code

### 3. ssh_disconnect

Disconnect from an SSH session.

**Parameters:**
- `connection_id` (required): Connection ID to disconnect

**Example:**
```json
{
  "connection_id": "user@example.com:22"
}
```

### 4. ssh_list_connections

List all active SSH connections.

**Parameters:** None

**Returns:** List of all active connections with their status

### 5. ssh_upload_file

Upload a file to remote machine via SCP.

**Parameters:**
- `connection_id` (required): Connection ID
- `local_path` (required): Local file path
- `remote_path` (required): Remote destination path

**Example:**
```json
{
  "connection_id": "user@example.com:22",
  "local_path": "/tmp/local.txt",
  "remote_path": "/home/user/remote.txt"
}
```

### 6. ssh_download_file

Download a file from remote machine via SCP.

**Parameters:**
- `connection_id` (required): Connection ID
- `remote_path` (required): Remote file path
- `local_path` (required): Local destination path

**Example:**
```json
{
  "connection_id": "user@example.com:22",
  "remote_path": "/home/user/remote.txt",
  "local_path": "/tmp/local.txt"
}
```

### 7. ssh_list_local_files

List files and directories in a local path.

**Parameters:**
- `path` (optional): Local directory path to list (defaults to current directory)

**Example:**
```json
{
  "path": "/home/user/documents"
}
```

**Returns:** List of files and directories with their names, paths, types, sizes, and modification times

### 8. ssh_get_local_file_info

Get detailed information about a local file or directory.

**Parameters:**
- `path` (required): Local file or directory path

**Example:**
```json
{
  "path": "/home/user/config.json"
}
```

**Returns:** Detailed information including size, creation/modification times, permissions, and file type

### 9. ssh_check_local_path

Check if a local path exists and determine its type.

**Parameters:**
- `path` (required): Local path to check

**Example:**
```json
{
  "path": "/home/user/data"
}
```

**Returns:** Whether the path exists, its type (file/directory/none), and absolute path

### 10. ssh_read_local_file

Read contents of a local text file.

**Parameters:**
- `path` (required): Local file path to read
- `max_bytes` (optional): Maximum bytes to read (default: 1MB)

**Example:**
```json
{
  "path": "/home/user/config.json",
  "max_bytes": 1048576
}
```

**Returns:** File contents, size, and encoding information

### 11. ssh_create_local_directory

Create a local directory.

**Parameters:**
- `path` (required): Local directory path to create
- `recursive` (optional): Create parent directories if they don't exist (default: true)

**Example:**
```json
{
  "path": "/home/user/downloads/new-folder",
  "recursive": true
}
```

**Returns:** Success status and created directory path

## Usage Examples

### Example 1: Connect and Execute Commands

```
User: Connect to my server at 192.168.1.100 with username 'admin' and password 'secret'

Claude: [Uses ssh_connect tool]

User: List the files in /var/log

Claude: [Uses ssh_execute tool with command "ls -la /var/log"]

User: Disconnect

Claude: [Uses ssh_disconnect tool]
```

### Example 2: Using SSH Keys

```
User: Connect to github.com using my SSH key at ~/.ssh/id_rsa

Claude: [Uses ssh_connect with private_key_path]
```

### Example 3: File Transfer

```
User: Upload config.json to the remote server at /etc/app/config.json

Claude: [Uses ssh_upload_file tool]

User: Download the logs from /var/log/app.log

Claude: [Uses ssh_download_file tool]
```

### Example 4: Local File System Operations

```
User: List files in my Downloads folder

Claude: [Uses ssh_list_local_files with path="/home/user/Downloads"]

User: What's the size of document.pdf?

Claude: [Uses ssh_get_local_file_info with path="/home/user/Downloads/document.pdf"]

User: Create a backup directory

Claude: [Uses ssh_create_local_directory with path="/home/user/backup"]

User: Show me the contents of config.json

Claude: [Uses ssh_read_local_file with path="/home/user/config.json"]

User: Check if the data folder exists

Claude: [Uses ssh_check_local_path with path="/home/user/data"]
```

### Example 5: Combined Workflow - Browse and Transfer

```
User: Connect to my server and transfer all log files from my local logs directory

Claude:
1. [Uses ssh_list_local_files to browse local logs directory]
2. [Uses ssh_connect to connect to the remote server]
3. [Uses ssh_upload_file for each log file found]
4. [Uses ssh_execute to verify files on remote server]
```

## Security Considerations

- **Credentials**: This server handles sensitive SSH credentials. Use secure methods to provide credentials.
- **Private Keys**: Keep private keys secure and use passphrase-protected keys when possible.
- **Network Security**: Ensure SSH connections are made over trusted networks or VPNs.
- **Firewall**: Configure firewalls to allow SSH traffic only from trusted sources.
- **Key-Based Auth**: Prefer key-based authentication over passwords when possible.
- **Local File Access**: This server can read and write to the local file system. Be cautious when specifying file paths and ensure you trust the MCP client accessing your system.

## Dependencies

- [ModelContextProtocol](https://github.com/modelcontextprotocol/dotnet-sdk) - MCP SDK for .NET
- [SSH.NET](https://github.com/sshnet/SSH.NET) - SSH client library for .NET

## Troubleshooting

### Connection Timeout

If connections timeout, check:
- Remote host is reachable: `ping <host>`
- SSH port is open: `telnet <host> 22`
- Firewall rules allow SSH traffic
- SSH service is running on remote machine

### Authentication Failed

If authentication fails:
- Verify username and password/key are correct
- Check SSH key permissions (should be 600)
- Ensure public key is in remote `~/.ssh/authorized_keys`
- Check SSH server logs on remote machine

### File Transfer Issues

If file transfers fail:
- Verify file paths exist and are accessible
- Check file permissions on both local and remote
- Ensure sufficient disk space on destination

## License

MIT

## Contributing

Contributions are welcome! Please feel free to submit pull requests or open issues for bugs and feature requests.
