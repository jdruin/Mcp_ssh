using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Renci.SshNet;

namespace McpSshServer;

/// <summary>
/// SSH connection information
/// </summary>
public class SshConnectionInfo
{
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
    public string Username { get; set; } = string.Empty;
    public string? Password { get; set; }
    public string? PrivateKeyPath { get; set; }
    public string? PrivateKeyPassphrase { get; set; }
}

/// <summary>
/// MCP SSH Server - Provides SSH capabilities through MCP protocol
/// </summary>
public class McpSshServer
{
    private readonly Dictionary<string, SshClient> _connections = new();
    private readonly Dictionary<string, ScpClient> _scpConnections = new();
    private readonly object _lock = new();

    public async Task RunAsync()
    {
        var server = new MCPServer(
            new ServerOptions(
                "mcp-ssh-server",
                "1.0.0"
            ),
            new ServerCapabilities(
                Tools: new ToolCapabilities(ListChanged: false)
            )
        );

        // Register tools
        server.RegisterTool("ssh_connect", "Connect to a remote machine via SSH", this.ConnectTool);
        server.RegisterTool("ssh_execute", "Execute a command on a connected SSH session", this.ExecuteTool);
        server.RegisterTool("ssh_disconnect", "Disconnect from an SSH session", this.DisconnectTool);
        server.RegisterTool("ssh_list_connections", "List all active SSH connections", this.ListConnectionsTool);
        server.RegisterTool("ssh_upload_file", "Upload a file to remote machine via SCP", this.UploadFileTool);
        server.RegisterTool("ssh_download_file", "Download a file from remote machine via SCP", this.DownloadFileTool);

        await server.ConnectAsync(
            new StdioTransport(Console.OpenStandardInput(), Console.OpenStandardOutput())
        );

        await server.RunAsync();
    }

    private async Task<object> ConnectTool(IDictionary<string, object?> arguments)
    {
        try
        {
            var host = arguments["host"]?.ToString() ?? throw new ArgumentException("host is required");
            var port = arguments.TryGetValue("port", out var portObj) && portObj != null
                ? Convert.ToInt32(portObj)
                : 22;
            var username = arguments["username"]?.ToString() ?? throw new ArgumentException("username is required");
            var password = arguments.TryGetValue("password", out var pwd) ? pwd?.ToString() : null;
            var privateKeyPath = arguments.TryGetValue("private_key_path", out var keyPath) ? keyPath?.ToString() : null;
            var privateKeyPassphrase = arguments.TryGetValue("private_key_passphrase", out var passphrase) ? passphrase?.ToString() : null;

            var connectionId = $"{username}@{host}:{port}";

            lock (_lock)
            {
                if (_connections.ContainsKey(connectionId))
                {
                    return new { success = false, message = $"Already connected to {connectionId}" };
                }
            }

            SshClient? sshClient = null;
            ScpClient? scpClient = null;

            // Create SSH client with authentication
            if (!string.IsNullOrEmpty(privateKeyPath))
            {
                // Key-based authentication
                PrivateKeyFile keyFile;
                if (!string.IsNullOrEmpty(privateKeyPassphrase))
                {
                    keyFile = new PrivateKeyFile(privateKeyPath, privateKeyPassphrase);
                }
                else
                {
                    keyFile = new PrivateKeyFile(privateKeyPath);
                }

                sshClient = new SshClient(host, port, username, keyFile);
                scpClient = new ScpClient(host, port, username, keyFile);
            }
            else if (!string.IsNullOrEmpty(password))
            {
                // Password-based authentication
                sshClient = new SshClient(host, port, username, password);
                scpClient = new ScpClient(host, port, username, password);
            }
            else
            {
                return new { success = false, message = "Either password or private_key_path must be provided" };
            }

            // Connect
            await Task.Run(() =>
            {
                sshClient.Connect();
                scpClient.Connect();
            });

            lock (_lock)
            {
                _connections[connectionId] = sshClient;
                _scpConnections[connectionId] = scpClient;
            }

            return new
            {
                success = true,
                message = $"Successfully connected to {connectionId}",
                connection_id = connectionId
            };
        }
        catch (Exception ex)
        {
            return new
            {
                success = false,
                message = $"Connection failed: {ex.Message}"
            };
        }
    }

    private async Task<object> ExecuteTool(IDictionary<string, object?> arguments)
    {
        try
        {
            var connectionId = arguments["connection_id"]?.ToString() ?? throw new ArgumentException("connection_id is required");
            var command = arguments["command"]?.ToString() ?? throw new ArgumentException("command is required");
            var timeout = arguments.TryGetValue("timeout_seconds", out var timeoutObj) && timeoutObj != null
                ? Convert.ToInt32(timeoutObj)
                : 30;

            SshClient? client;
            lock (_lock)
            {
                if (!_connections.TryGetValue(connectionId, out client))
                {
                    return new { success = false, message = $"No active connection found for {connectionId}" };
                }
            }

            if (!client.IsConnected)
            {
                return new { success = false, message = $"Connection {connectionId} is not connected" };
            }

            var result = await Task.Run(() =>
            {
                using var cmd = client.CreateCommand(command);
                cmd.CommandTimeout = TimeSpan.FromSeconds(timeout);
                var output = cmd.Execute();
                return new
                {
                    stdout = output,
                    stderr = cmd.Error,
                    exit_code = cmd.ExitStatus
                };
            });

            return new
            {
                success = true,
                connection_id = connectionId,
                command = command,
                stdout = result.stdout,
                stderr = result.stderr,
                exit_code = result.exit_code
            };
        }
        catch (Exception ex)
        {
            return new
            {
                success = false,
                message = $"Command execution failed: {ex.Message}"
            };
        }
    }

    private Task<object> DisconnectTool(IDictionary<string, object?> arguments)
    {
        try
        {
            var connectionId = arguments["connection_id"]?.ToString() ?? throw new ArgumentException("connection_id is required");

            lock (_lock)
            {
                if (_connections.TryGetValue(connectionId, out var sshClient))
                {
                    sshClient.Disconnect();
                    sshClient.Dispose();
                    _connections.Remove(connectionId);
                }

                if (_scpConnections.TryGetValue(connectionId, out var scpClient))
                {
                    scpClient.Disconnect();
                    scpClient.Dispose();
                    _scpConnections.Remove(connectionId);
                }
            }

            return Task.FromResult<object>(new
            {
                success = true,
                message = $"Disconnected from {connectionId}"
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult<object>(new
            {
                success = false,
                message = $"Disconnect failed: {ex.Message}"
            });
        }
    }

    private Task<object> ListConnectionsTool(IDictionary<string, object?> arguments)
    {
        lock (_lock)
        {
            var connections = _connections.Select(kvp => new
            {
                connection_id = kvp.Key,
                is_connected = kvp.Value.IsConnected
            }).ToList();

            return Task.FromResult<object>(new
            {
                success = true,
                connections = connections,
                count = connections.Count
            });
        }
    }

    private async Task<object> UploadFileTool(IDictionary<string, object?> arguments)
    {
        try
        {
            var connectionId = arguments["connection_id"]?.ToString() ?? throw new ArgumentException("connection_id is required");
            var localPath = arguments["local_path"]?.ToString() ?? throw new ArgumentException("local_path is required");
            var remotePath = arguments["remote_path"]?.ToString() ?? throw new ArgumentException("remote_path is required");

            ScpClient? scpClient;
            lock (_lock)
            {
                if (!_scpConnections.TryGetValue(connectionId, out scpClient))
                {
                    return new { success = false, message = $"No active connection found for {connectionId}" };
                }
            }

            if (!File.Exists(localPath))
            {
                return new { success = false, message = $"Local file not found: {localPath}" };
            }

            await Task.Run(() =>
            {
                using var fileStream = File.OpenRead(localPath);
                scpClient.Upload(fileStream, remotePath);
            });

            return new
            {
                success = true,
                message = $"File uploaded successfully",
                local_path = localPath,
                remote_path = remotePath,
                connection_id = connectionId
            };
        }
        catch (Exception ex)
        {
            return new
            {
                success = false,
                message = $"File upload failed: {ex.Message}"
            };
        }
    }

    private async Task<object> DownloadFileTool(IDictionary<string, object?> arguments)
    {
        try
        {
            var connectionId = arguments["connection_id"]?.ToString() ?? throw new ArgumentException("connection_id is required");
            var remotePath = arguments["remote_path"]?.ToString() ?? throw new ArgumentException("remote_path is required");
            var localPath = arguments["local_path"]?.ToString() ?? throw new ArgumentException("local_path is required");

            ScpClient? scpClient;
            lock (_lock)
            {
                if (!_scpConnections.TryGetValue(connectionId, out scpClient))
                {
                    return new { success = false, message = $"No active connection found for {connectionId}" };
                }
            }

            await Task.Run(() =>
            {
                using var fileStream = File.OpenWrite(localPath);
                scpClient.Download(remotePath, fileStream);
            });

            return new
            {
                success = true,
                message = $"File downloaded successfully",
                remote_path = remotePath,
                local_path = localPath,
                connection_id = connectionId
            };
        }
        catch (Exception ex)
        {
            return new
            {
                success = false,
                message = $"File download failed: {ex.Message}"
            };
        }
    }
}

class Program
{
    static async Task Main(string[] args)
    {
        var server = new McpSshServer();
        await server.RunAsync();
    }
}
