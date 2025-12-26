using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Renci.SshNet;

namespace McpSshServer;

[McpServerToolType]
public static class McpSshServer
{
    private static readonly Dictionary<string, SshClient> _connections = new();
    private static readonly Dictionary<string, ScpClient> _scpConnections = new();
    private static readonly object _lock = new();

    // OpenTelemetry instrumentation
    private static readonly ActivitySource ActivitySource = new("McpSshServer", "1.0.0");
    private static readonly Meter Meter = new("McpSshServer", "1.0.0");

    // Metrics
    private static readonly Counter<long> ConnectionCounter = Meter.CreateCounter<long>(
        "mcp.ssh.connections.total",
        description: "Total number of SSH connection attempts");

    private static readonly Counter<long> CommandCounter = Meter.CreateCounter<long>(
        "mcp.ssh.commands.total",
        description: "Total number of SSH commands executed");

    private static readonly Counter<long> FileTransferCounter = Meter.CreateCounter<long>(
        "mcp.ssh.file_transfers.total",
        description: "Total number of file transfers");

    private static readonly Histogram<double> CommandDuration = Meter.CreateHistogram<double>(
        "mcp.ssh.command.duration",
        unit: "ms",
        description: "Duration of SSH command execution");

    private static readonly Histogram<long> FileTransferSize = Meter.CreateHistogram<long>(
        "mcp.ssh.file_transfer.size",
        unit: "bytes",
        description: "Size of file transfers");

    private static readonly ObservableGauge<int> ActiveConnections = Meter.CreateObservableGauge(
        "mcp.ssh.connections.active",
        () => _connections.Count,
        description: "Number of active SSH connections");

    [McpServerTool, Description("Connect to a remote machine via SSH")]
    public static async Task<object> Connect(
        [Description("The remote host to connect to")] string host,
        [Description("The remote port (default 22)")] int port = 22,
        [Description("The username for authentication")] string username = "",
        [Description("The password for authentication")] string? password = null,
        [Description("Path to the private key file")] string? private_key_path = null,
        [Description("Passphrase for the private key")] string? private_key_passphrase = null)
    {
        using var activity = ActivitySource.StartActivity("ssh.connect", ActivityKind.Client);
        activity?.SetTag("ssh.host", host);
        activity?.SetTag("ssh.port", port);
        activity?.SetTag("ssh.username", username);
        activity?.SetTag("ssh.auth_method", !string.IsNullOrEmpty(private_key_path) ? "key" : "password");

        try
        {
            if (string.IsNullOrEmpty(username)) throw new ArgumentException("username is required");

            var connectionId = $"{username}@{host}:{port}";
            activity?.SetTag("ssh.connection_id", connectionId);

            lock (_lock)
            {
                if (_connections.ContainsKey(connectionId))
                {
                    ConnectionCounter.Add(1, new("result", "already_connected"), new("host", host));
                    activity?.SetStatus(ActivityStatusCode.Error, "Already connected");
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
                ConnectionCounter.Add(1, new("result", "missing_credentials"), new("host", host));
                activity?.SetStatus(ActivityStatusCode.Error, "Missing credentials");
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

            ConnectionCounter.Add(1, new("result", "success"), new("host", host));
            activity?.SetStatus(ActivityStatusCode.Ok);

            return new
            {
                success = true,
                message = $"Successfully connected to {connectionId}",
                connection_id = connectionId
            };
        }
        catch (Exception ex)
        {
            ConnectionCounter.Add(1, new("result", "error"), new("host", host));
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.RecordException(ex);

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
        using var activity = ActivitySource.StartActivity("ssh.execute", ActivityKind.Client);
        activity?.SetTag("ssh.connection_id", connection_id);
        activity?.SetTag("ssh.command", command);
        activity?.SetTag("ssh.timeout_seconds", timeout_seconds);

        var startTime = Stopwatch.GetTimestamp();

        try
        {
            SshClient? client;
            lock (_lock)
            {
                if (!_connections.TryGetValue(connection_id, out client))
                {
                    activity?.SetStatus(ActivityStatusCode.Error, "Connection not found");
                    return new { success = false, message = $"No active connection found for {connection_id}" };
                }
            }

            if (!client.IsConnected)
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Connection not active");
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

            var duration = Stopwatch.GetElapsedTime(startTime).TotalMilliseconds;
            CommandDuration.Record(duration,
                new("connection_id", connection_id),
                new("exit_code", result.exit_code.ToString()));
            CommandCounter.Add(1,
                new("result", "success"),
                new("exit_code", result.exit_code.ToString()));

            activity?.SetTag("ssh.exit_code", result.exit_code);
            activity?.SetStatus(ActivityStatusCode.Ok);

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
            var duration = Stopwatch.GetElapsedTime(startTime).TotalMilliseconds;
            CommandDuration.Record(duration,
                new("connection_id", connection_id),
                new("exit_code", "error"));
            CommandCounter.Add(1, new("result", "error"));

            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.RecordException(ex);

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
        using var activity = ActivitySource.StartActivity("ssh.disconnect", ActivityKind.Client);
        activity?.SetTag("ssh.connection_id", connection_id);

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

            activity?.SetStatus(ActivityStatusCode.Ok);

            return new
            {
                success = true,
                message = $"Disconnected from {connection_id}"
            };
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.RecordException(ex);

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
        using var activity = ActivitySource.StartActivity("ssh.list_connections", ActivityKind.Server);

        lock (_lock)
        {
            var connections = _connections.Select(kvp => new
            {
                connection_id = kvp.Key,
                is_connected = kvp.Value.IsConnected
            }).ToList();

            activity?.SetTag("ssh.connections.count", connections.Count);
            activity?.SetStatus(ActivityStatusCode.Ok);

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
        using var activity = ActivitySource.StartActivity("ssh.upload_file", ActivityKind.Client);
        activity?.SetTag("ssh.connection_id", connection_id);
        activity?.SetTag("ssh.local_path", local_path);
        activity?.SetTag("ssh.remote_path", remote_path);

        try
        {
            ScpClient? scpClient;
            lock (_lock)
            {
                if (!_scpConnections.TryGetValue(connection_id, out scpClient))
                {
                    activity?.SetStatus(ActivityStatusCode.Error, "Connection not found");
                    return new { success = false, message = $"No active connection found for {connection_id}" };
                }
            }

            if (!File.Exists(local_path))
            {
                activity?.SetStatus(ActivityStatusCode.Error, "File not found");
                return new { success = false, message = $"Local file not found: {local_path}" };
            }

            var fileInfo = new FileInfo(local_path);
            var fileSize = fileInfo.Length;
            activity?.SetTag("ssh.file_size", fileSize);

            await Task.Run(() =>
            {
                using var fileStream = File.OpenRead(local_path);
                scpClient.Upload(fileStream, remote_path);
            });

            FileTransferCounter.Add(1, new("direction", "upload"), new("result", "success"));
            FileTransferSize.Record(fileSize, new("direction", "upload"));
            activity?.SetStatus(ActivityStatusCode.Ok);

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
            FileTransferCounter.Add(1, new("direction", "upload"), new("result", "error"));
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.RecordException(ex);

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
        using var activity = ActivitySource.StartActivity("ssh.download_file", ActivityKind.Client);
        activity?.SetTag("ssh.connection_id", connection_id);
        activity?.SetTag("ssh.remote_path", remote_path);
        activity?.SetTag("ssh.local_path", local_path);

        try
        {
            ScpClient? scpClient;
            lock (_lock)
            {
                if (!_scpConnections.TryGetValue(connection_id, out scpClient))
                {
                    activity?.SetStatus(ActivityStatusCode.Error, "Connection not found");
                    return new { success = false, message = $"No active connection found for {connection_id}" };
                }
            }

            await Task.Run(() =>
            {
                using var fileStream = File.OpenWrite(local_path);
                scpClient.Download(remote_path, fileStream);
            });

            var fileInfo = new FileInfo(local_path);
            var fileSize = fileInfo.Length;
            activity?.SetTag("ssh.file_size", fileSize);

            FileTransferCounter.Add(1, new("direction", "download"), new("result", "success"));
            FileTransferSize.Record(fileSize, new("direction", "download"));
            activity?.SetStatus(ActivityStatusCode.Ok);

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
            FileTransferCounter.Add(1, new("direction", "download"), new("result", "error"));
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.RecordException(ex);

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
        using var activity = ActivitySource.StartActivity("local.list_files", ActivityKind.Server);

        try
        {
            var targetPath = string.IsNullOrEmpty(path) ? Directory.GetCurrentDirectory() : path;
            activity?.SetTag("local.path", targetPath);

            if (!Directory.Exists(targetPath))
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Directory not found");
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

            activity?.SetTag("local.entries_count", entries.Count);
            activity?.SetStatus(ActivityStatusCode.Ok);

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
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.RecordException(ex);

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
        using var activity = ActivitySource.StartActivity("local.get_file_info", ActivityKind.Server);
        activity?.SetTag("local.path", path);

        try
        {
            if (File.Exists(path))
            {
                var fileInfo = new FileInfo(path);
                activity?.SetTag("local.type", "file");
                activity?.SetTag("local.size", fileInfo.Length);
                activity?.SetStatus(ActivityStatusCode.Ok);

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

                activity?.SetTag("local.type", "directory");
                activity?.SetTag("local.file_count", fileCount);
                activity?.SetTag("local.directory_count", dirCount);
                activity?.SetStatus(ActivityStatusCode.Ok);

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
                activity?.SetStatus(ActivityStatusCode.Error, "Path not found");
                return new { success = false, message = $"Path not found: {path}" };
            }
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.RecordException(ex);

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
        using var activity = ActivitySource.StartActivity("local.check_path", ActivityKind.Server);
        activity?.SetTag("local.path", path);

        try
        {
            var fileExists = File.Exists(path);
            var dirExists = Directory.Exists(path);
            var pathType = fileExists ? "file" : dirExists ? "directory" : "none";

            activity?.SetTag("local.exists", fileExists || dirExists);
            activity?.SetTag("local.type", pathType);
            activity?.SetStatus(ActivityStatusCode.Ok);

            return new
            {
                success = true,
                path = path,
                exists = fileExists || dirExists,
                type = pathType,
                absolute_path = Path.GetFullPath(path)
            };
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.RecordException(ex);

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
        using var activity = ActivitySource.StartActivity("local.read_file", ActivityKind.Server);
        activity?.SetTag("local.path", path);
        activity?.SetTag("local.max_bytes", max_bytes);

        try
        {
            if (!File.Exists(path))
            {
                activity?.SetStatus(ActivityStatusCode.Error, "File not found");
                return new { success = false, message = $"File not found: {path}" };
            }

            var fileInfo = new FileInfo(path);
            activity?.SetTag("local.file_size", fileInfo.Length);

            if (fileInfo.Length > max_bytes)
            {
                activity?.SetStatus(ActivityStatusCode.Error, "File too large");
                return new
                {
                    success = false,
                    message = $"File too large ({FormatBytes(fileInfo.Length)}). Maximum allowed: {FormatBytes(max_bytes)}"
                };
            }

            var content = await File.ReadAllTextAsync(path);

            activity?.SetStatus(ActivityStatusCode.Ok);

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
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.RecordException(ex);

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
        using var activity = ActivitySource.StartActivity("local.create_directory", ActivityKind.Server);
        activity?.SetTag("local.path", path);
        activity?.SetTag("local.recursive", recursive);

        try
        {
            if (Directory.Exists(path))
            {
                activity?.SetTag("local.already_exists", true);
                activity?.SetStatus(ActivityStatusCode.Ok);

                return new
                {
                    success = true,
                    message = $"Directory already exists: {path}",
                    path = Path.GetFullPath(path)
                };
            }

            var dirInfo = Directory.CreateDirectory(path);

            activity?.SetTag("local.already_exists", false);
            activity?.SetStatus(ActivityStatusCode.Ok);

            return new
            {
                success = true,
                message = $"Directory created successfully",
                path = dirInfo.FullName
            };
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.RecordException(ex);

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

        // Configure logging
        builder.Logging.AddConsole(consoleLogOptions =>
        {
            // Configure all logs to go to stderr
            consoleLogOptions.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        // Configure OpenTelemetry
        var serviceName = "McpSshServer";
        var serviceVersion = "1.0.0";

        // Add OpenTelemetry Tracing
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(serviceName: serviceName, serviceVersion: serviceVersion)
                .AddAttributes(new Dictionary<string, object>
                {
                    ["deployment.environment"] = Environment.GetEnvironmentVariable("ENVIRONMENT") ?? "development",
                    ["host.name"] = Environment.MachineName
                }))
            .WithTracing(tracing => tracing
                .AddSource("McpSshServer")
                .SetSampler(new AlwaysOnSampler())
                .AddConsoleExporter(options =>
                {
                    options.Targets = OpenTelemetry.Exporter.ConsoleExporterOutputTargets.Console;
                })
                .AddOtlpExporter(options =>
                {
                    // Configure OTLP endpoint via environment variable
                    // Example: export OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317
                    var endpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
                    if (!string.IsNullOrEmpty(endpoint))
                    {
                        options.Endpoint = new Uri(endpoint);
                    }
                }))
            .WithMetrics(metrics => metrics
                .AddMeter("McpSshServer")
                .AddRuntimeInstrumentation()
                .AddConsoleExporter(options =>
                {
                    options.Targets = OpenTelemetry.Exporter.ConsoleExporterOutputTargets.Console;
                })
                .AddOtlpExporter(options =>
                {
                    var endpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
                    if (!string.IsNullOrEmpty(endpoint))
                    {
                        options.Endpoint = new Uri(endpoint);
                    }
                }));

        // Configure MCP Server
        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithToolsFromAssembly();

        await builder.Build().RunAsync();
    }
}
