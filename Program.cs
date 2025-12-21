using System.Text;
using System.Text.Json;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Renci.SshNet;

namespace McpSshServer;

[McpServerToolType]
public static class McpSshServer
{
    private static readonly Dictionary<string, SshClient> _connections = new();
    private static readonly Dictionary<string, ScpClient> _scpConnections = new();
    private static readonly object _lock = new();

    [McpServerTool, Description("Connect to a remote machine via SSH")]
    public static async Task<object> Connect(
        [Description("The remote host to connect to")] string host,
        [Description("The remote port (default 22)")] int port = 22,
        [Description("The username for authentication")] string username = "",
        [Description("The password for authentication")] string? password = null,
        [Description("Path to the private key file")] string? private_key_path = null,
        [Description("Passphrase for the private key")] string? private_key_passphrase = null)
    {
        try
        {
            if (string.IsNullOrEmpty(username)) throw new ArgumentException("username is required");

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
            if (!string.IsNullOrEmpty(private_key_path))
            {
                // Key-based authentication
                PrivateKeyFile keyFile;
                if (!string.IsNullOrEmpty(private_key_passphrase))
                {
                    keyFile = new PrivateKeyFile(private_key_path, private_key_passphrase);
                }
                else
                {
                    keyFile = new PrivateKeyFile(private_key_path);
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

    [McpServerTool, Description("Execute a command on a connected SSH session")]
    public static async Task<object> Execute(
        [Description("The connection ID returned from connect")] string connection_id,
        [Description("The command to execute")] string command,
        [Description("Timeout in seconds")] int timeout_seconds = 30)
    {
        try
        {
            SshClient? client;
            lock (_lock)
            {
                if (!_connections.TryGetValue(connection_id, out client))
                {
                    return new { success = false, message = $"No active connection found for {connection_id}" };
                }
            }

            if (!client.IsConnected)
            {
                return new { success = false, message = $"Connection {connection_id} is not connected" };
            }

            var result = await Task.Run(() =>
            {
                using var cmd = client.CreateCommand(command);
                cmd.CommandTimeout = TimeSpan.FromSeconds(timeout_seconds);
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
                connection_id = connection_id,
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

    [McpServerTool, Description("Disconnect from an SSH session")]
    public static object Disconnect(
        [Description("The connection ID to disconnect")] string connection_id)
    {
        try
        {
            lock (_lock)
            {
                if (_connections.TryGetValue(connection_id, out var sshClient))
                {
                    sshClient.Disconnect();
                    sshClient.Dispose();
                    _connections.Remove(connection_id);
                }

                if (_scpConnections.TryGetValue(connection_id, out var scpClient))
                {
                    scpClient.Disconnect();
                    scpClient.Dispose();
                    _scpConnections.Remove(connection_id);
                }
            }

            return new
            {
                success = true,
                message = $"Disconnected from {connection_id}"
            };
        }
        catch (Exception ex)
        {
            return new
            {
                success = false,
                message = $"Disconnect failed: {ex.Message}"
            };
        }
    }

    [McpServerTool, Description("List all active SSH connections")]
    public static object ListConnections()
    {
        lock (_lock)
        {
            var connections = _connections.Select(kvp => new
            {
                connection_id = kvp.Key,
                is_connected = kvp.Value.IsConnected
            }).ToList();

            return new
            {
                success = true,
                connections = connections,
                count = connections.Count
            };
        }
    }

    [McpServerTool, Description("Upload a file to remote machine via SCP")]
    public static async Task<object> UploadFile(
        [Description("The connection ID")] string connection_id,
        [Description("Local path of the file")] string local_path,
        [Description("Remote path for the file")] string remote_path)
    {
        try
        {
            ScpClient? scpClient;
            lock (_lock)
            {
                if (!_scpConnections.TryGetValue(connection_id, out scpClient))
                {
                    return new { success = false, message = $"No active connection found for {connection_id}" };
                }
            }

            if (!File.Exists(local_path))
            {
                return new { success = false, message = $"Local file not found: {local_path}" };
            }

            await Task.Run(() =>
            {
                using var fileStream = File.OpenRead(local_path);
                scpClient.Upload(fileStream, remote_path);
            });

            return new
            {
                success = true,
                message = $"File uploaded successfully",
                local_path = local_path,
                remote_path = remote_path,
                connection_id = connection_id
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

    [McpServerTool, Description("Download a file from remote machine via SCP")]
    public static async Task<object> DownloadFile(
        [Description("The connection ID")] string connection_id,
        [Description("Remote path of the file")] string remote_path,
        [Description("Local path for the file")] string local_path)
    {
        try
        {
            ScpClient? scpClient;
            lock (_lock)
            {
                if (!_scpConnections.TryGetValue(connection_id, out scpClient))
                {
                    return new { success = false, message = $"No active connection found for {connection_id}" };
                }
            }

            await Task.Run(() =>
            {
                using var fileStream = File.OpenWrite(local_path);
                scpClient.Download(remote_path, fileStream);
            });

            return new
            {
                success = true,
                message = $"File downloaded successfully",
                remote_path = remote_path,
                local_path = local_path,
                connection_id = connection_id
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
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.AddConsole(consoleLogOptions =>
        {
            // Configure all logs to go to stderr
            consoleLogOptions.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithToolsFromAssembly();

        await builder.Build().RunAsync();
    }
}
