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

    [McpServerTool, Description("List files and directories in a local path")]
    public static object ListLocalFiles(
        [Description("Local directory path to list (defaults to current directory)")] string? path = null)
    {
        try
        {
            var targetPath = string.IsNullOrEmpty(path) ? Directory.GetCurrentDirectory() : path;

            if (!Directory.Exists(targetPath))
            {
                return new { success = false, message = $"Directory not found: {targetPath}" };
            }

            var entries = new List<object>();

            // Get directories
            foreach (var dir in Directory.GetDirectories(targetPath))
            {
                var dirInfo = new DirectoryInfo(dir);
                entries.Add(new
                {
                    name = dirInfo.Name,
                    path = dirInfo.FullName,
                    type = "directory",
                    modified = dirInfo.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")
                });
            }

            // Get files
            foreach (var file in Directory.GetFiles(targetPath))
            {
                var fileInfo = new FileInfo(file);
                entries.Add(new
                {
                    name = fileInfo.Name,
                    path = fileInfo.FullName,
                    type = "file",
                    size = fileInfo.Length,
                    modified = fileInfo.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")
                });
            }

            return new
            {
                success = true,
                path = targetPath,
                entries = entries,
                count = entries.Count
            };
        }
        catch (Exception ex)
        {
            return new
            {
                success = false,
                message = $"Failed to list directory: {ex.Message}"
            };
        }
    }

    [McpServerTool, Description("Get detailed information about a local file or directory")]
    public static object GetLocalFileInfo(
        [Description("Local file or directory path")] string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var fileInfo = new FileInfo(path);
                return new
                {
                    success = true,
                    type = "file",
                    path = fileInfo.FullName,
                    name = fileInfo.Name,
                    size = fileInfo.Length,
                    size_human = FormatBytes(fileInfo.Length),
                    created = fileInfo.CreationTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    modified = fileInfo.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    accessed = fileInfo.LastAccessTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    extension = fileInfo.Extension,
                    is_readonly = fileInfo.IsReadOnly
                };
            }
            else if (Directory.Exists(path))
            {
                var dirInfo = new DirectoryInfo(path);
                var fileCount = dirInfo.GetFiles().Length;
                var dirCount = dirInfo.GetDirectories().Length;

                return new
                {
                    success = true,
                    type = "directory",
                    path = dirInfo.FullName,
                    name = dirInfo.Name,
                    created = dirInfo.CreationTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    modified = dirInfo.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    accessed = dirInfo.LastAccessTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    file_count = fileCount,
                    directory_count = dirCount
                };
            }
            else
            {
                return new { success = false, message = $"Path not found: {path}" };
            }
        }
        catch (Exception ex)
        {
            return new
            {
                success = false,
                message = $"Failed to get file info: {ex.Message}"
            };
        }
    }

    [McpServerTool, Description("Check if a local path exists and determine its type")]
    public static object CheckLocalPath(
        [Description("Local path to check")] string path)
    {
        try
        {
            var fileExists = File.Exists(path);
            var dirExists = Directory.Exists(path);

            return new
            {
                success = true,
                path = path,
                exists = fileExists || dirExists,
                type = fileExists ? "file" : dirExists ? "directory" : "none",
                absolute_path = Path.GetFullPath(path)
            };
        }
        catch (Exception ex)
        {
            return new
            {
                success = false,
                message = $"Failed to check path: {ex.Message}"
            };
        }
    }

    [McpServerTool, Description("Read contents of a local text file")]
    public static async Task<object> ReadLocalFile(
        [Description("Local file path to read")] string path,
        [Description("Maximum bytes to read (default: 1MB)")] int max_bytes = 1048576)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new { success = false, message = $"File not found: {path}" };
            }

            var fileInfo = new FileInfo(path);
            if (fileInfo.Length > max_bytes)
            {
                return new
                {
                    success = false,
                    message = $"File too large ({FormatBytes(fileInfo.Length)}). Maximum allowed: {FormatBytes(max_bytes)}"
                };
            }

            var content = await File.ReadAllTextAsync(path);

            return new
            {
                success = true,
                path = path,
                content = content,
                size = fileInfo.Length,
                size_human = FormatBytes(fileInfo.Length),
                encoding = "UTF-8"
            };
        }
        catch (Exception ex)
        {
            return new
            {
                success = false,
                message = $"Failed to read file: {ex.Message}"
            };
        }
    }

    [McpServerTool, Description("Create a local directory")]
    public static object CreateLocalDirectory(
        [Description("Local directory path to create")] string path,
        [Description("Create parent directories if they don't exist")] bool recursive = true)
    {
        try
        {
            if (Directory.Exists(path))
            {
                return new
                {
                    success = true,
                    message = $"Directory already exists: {path}",
                    path = Path.GetFullPath(path)
                };
            }

            var dirInfo = Directory.CreateDirectory(path);

            return new
            {
                success = true,
                message = $"Directory created successfully",
                path = dirInfo.FullName
            };
        }
        catch (Exception ex)
        {
            return new
            {
                success = false,
                message = $"Failed to create directory: {ex.Message}"
            };
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB", "TB" };
        double len = bytes;
        int order = 0;
        while (len >= 1024 && order < sizes.Length - 1)
        {
            order++;
            len = len / 1024;
        }
        return $"{len:0.##} {sizes[order]}";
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
