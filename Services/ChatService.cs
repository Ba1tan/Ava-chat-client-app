using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reactive.Subjects;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;

namespace ChatClient.Services;

public class ChatService : IDisposable
{
    private Socket? _socket;
    private bool _isConnected;
    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _listenerTask;

    // File download state
    private TaskCompletionSource<byte[]>? _fileDownloadTcs;
    private int _expectedFileSize = 0;
    private MemoryStream _fileBuffer = new();
    private DateTime _downloadStartTime;
    private int _lastProgressReport = 0;

    // File upload state
    private TaskCompletionSource<bool>? _fileUploadReadyTcs;
    private TaskCompletionSource<bool>? _fileUploadCompleteTcs;
    private string? _currentUploadTransferId = null;
    private CancellationTokenSource? _fileUploadCancellation = null;
    private readonly Dictionary<string, TaskCompletionSource<bool>> _pendingFileUploads = new();

    public bool IsConnected => _isConnected && _socket?.Connected == true;
    public string Username { get; private set; } = string.Empty;

    // Reactive subjects for UI binding
    private readonly Subject<string> _messagesSubject = new();
    private readonly Subject<List<string>> _usersSubject = new();
    private readonly Subject<FileTransferInfo> _fileTransferSubject = new();
    private readonly Subject<FileDownloadCompleted> _fileDownloadCompletedSubject = new();
    private readonly Subject<bool> _connectionStatusSubject = new();
    private readonly Subject<string> _errorSubject = new();
    private readonly Subject<FileUploadProgressInfo> _fileUploadProgressSubject = new();

    public IObservable<string> Messages => _messagesSubject;
    public IObservable<List<string>> Users => _usersSubject;
    public IObservable<FileTransferInfo> FileTransfers => _fileTransferSubject;
    public IObservable<FileDownloadCompleted> GetFileDownloadCompleted() => _fileDownloadCompletedSubject;
    public IObservable<bool> ConnectionStatus => _connectionStatusSubject;
    public IObservable<string> Errors => _errorSubject;
    public IObservable<FileUploadProgressInfo> FileUploadProgress => _fileUploadProgressSubject;

    public record FileTransferInfo(string FileName, string From, int FileSize, int FileId);
    public record FileDownloadCompleted(int FileId, string FilePath, bool Success, string Message);
    public record FileUploadProgressInfo(string FileName, int Percentage, string Status);

    // Keep track of file transfers for download size info
    private readonly Dictionary<int, FileTransferInfo> _fileTransfers = new();

    // Message buffer for incomplete text messages
    private readonly List<byte> _textBuffer = new();

    public async Task<bool> ConnectAsync(string host, int port)
    {
        try
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

            // Set socket options for better performance with large files
            _socket.ReceiveBufferSize = 2 * 1024 * 1024; // 2MB receive buffer
            _socket.SendBufferSize = 2 * 1024 * 1024; // 2MB send buffer
            _socket.NoDelay = true; // Disable Nagle's algorithm for lower latency

            // Set timeouts
            _socket.ReceiveTimeout = 30000; // 30 seconds
            _socket.SendTimeout = 30000; // 30 seconds

            await _socket.ConnectAsync(host, port);

            _isConnected = true;
            _cancellationTokenSource = new CancellationTokenSource();
            _listenerTask = Task.Run(ListenAsync);

            _connectionStatusSubject.OnNext(true);
            return true;
        }
        catch (Exception ex)
        {
            _errorSubject.OnNext($"Connection failed: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> SetUsernameAsync(string username)
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(username))
            return false;

        try
        {
            await SendAsync($"#setname|{username.Trim()}");
            Username = username.Trim();
            return true;
        }
        catch (Exception ex)
        {
            _errorSubject.OnNext($"Failed to set username: {ex.Message}");
            return false;
        }
    }

    public async Task SendMessageAsync(string message)
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(message))
            return;

        try
        {
            await SendAsync($"#message|{message}");
        }
        catch (Exception ex)
        {
            _errorSubject.OnNext($"Failed to send message: {ex.Message}");
        }
    }

    public async Task SendPrivateMessageAsync(string targetUser, string message)
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(targetUser) || string.IsNullOrWhiteSpace(message))
            return;

        try
        {
            await SendAsync($"#private|{targetUser}|{message}");
        }
        catch (Exception ex)
        {
            _errorSubject.OnNext($"Failed to send private message: {ex.Message}");
        }
    }

    public async Task SendFileAsync(string targetUser, string filePath)
    {
        if (!IsConnected || !File.Exists(filePath))
            return;

        var fileInfo = new FileInfo(filePath);
        var fileName = fileInfo.Name;

        // Check file size limit (5GB)
        if (fileInfo.Length > 5368709120)
        {
            _errorSubject.OnNext("File too large. Maximum file size is 5GB.");
            return;
        }

        _fileUploadProgressSubject.OnNext(new FileUploadProgressInfo(fileName, 0, "Preparing file transfer..."));

        try
        {
            // Read file data
            var fileBytes = await File.ReadAllBytesAsync(filePath);

            // Calculate file hash for verification
            using var hasher = SHA256.Create();
            var fileHash = Convert.ToBase64String(hasher.ComputeHash(fileBytes));

            // Step 1: Send file transfer request and wait for server ready acknowledgment
            var command = $"#sendfileto|{targetUser}|{fileBytes.Length}|{fileName}";

            Console.WriteLine($"[FILE] Sending file transfer request: {command}");

            _fileUploadReadyTcs = new TaskCompletionSource<bool>();
            _fileUploadCompleteTcs = new TaskCompletionSource<bool>();
            _fileUploadCancellation = new CancellationTokenSource();

            await SendAsync(command);
            _fileUploadProgressSubject.OnNext(new FileUploadProgressInfo(fileName, 0, "Waiting for server acknowledgment..."));

            // Wait for server to be ready (timeout after 30 seconds)
            using (var readyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                // Create combined cancellation token manually
                var combinedCts = new CancellationTokenSource();
                readyTimeout.Token.Register(() => combinedCts.Cancel());
                _fileUploadCancellation.Token.Register(() => combinedCts.Cancel());

                combinedCts.Token.Register(() => _fileUploadReadyTcs?.TrySetCanceled());

                try
                {
                    Console.WriteLine($"[FILE] Waiting for server ready acknowledgment...");
                    var ready = await _fileUploadReadyTcs.Task;
                    Console.WriteLine($"[FILE] Server ready result: {ready}");

                    if (!ready)
                    {
                        _errorSubject.OnNext("Server rejected file transfer");
                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    _errorSubject.OnNext("Timeout waiting for server ready acknowledgment");
                    return;
                }
            }

            _fileUploadProgressSubject.OnNext(new FileUploadProgressInfo(fileName, 0, "Server ready, starting transfer..."));

            // Small delay to ensure server is ready to receive startfile command
            await Task.Delay(100);

            // Step 2: Send start file transfer command
            if (_currentUploadTransferId != null)
            {
                Console.WriteLine($"[FILE] Sending startfile with transfer ID: {_currentUploadTransferId}");
                await SendAsync($"#startfile|{_currentUploadTransferId}");

                // Small delay to ensure server processes the startfile command
                await Task.Delay(100);
            }
            else
            {
                _errorSubject.OnNext("No transfer ID received from server");
                return;
            }

            // Step 3: Send file content with progress tracking and retries
            await SendFileDataWithRetries(fileBytes, fileName);

            // Step 4: Wait for completion confirmation (timeout based on file size)
            var timeoutSeconds = Math.Max(60, 60 + (fileBytes.Length / (1024 * 1024))); // 1 minute + 1 second per MB
            using (var completeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
            {
                // Create combined cancellation token manually
                var combinedCts = new CancellationTokenSource();
                completeTimeout.Token.Register(() => combinedCts.Cancel());
                _fileUploadCancellation.Token.Register(() => combinedCts.Cancel());

                combinedCts.Token.Register(() => _fileUploadCompleteTcs?.TrySetCanceled());

                try
                {
                    var success = await _fileUploadCompleteTcs.Task;
                    if (success)
                    {
                        _fileUploadProgressSubject.OnNext(new FileUploadProgressInfo(fileName, 100, "File sent successfully"));
                        _messagesSubject.OnNext($"File {fileName} sent to {targetUser} successfully");
                    }
                    else
                    {
                        _errorSubject.OnNext("File transfer failed on server");
                    }
                }
                catch (OperationCanceledException)
                {
                    _errorSubject.OnNext($"File transfer timeout after {timeoutSeconds} seconds");
                }
            }
        }
        catch (Exception ex)
        {
            _errorSubject.OnNext($"Failed to send file: {ex.Message}");
            _fileUploadProgressSubject.OnNext(new FileUploadProgressInfo(fileName, 0, $"Failed: {ex.Message}"));
        }
        finally
        {
            // Cleanup upload state
            _fileUploadReadyTcs = null;
            _fileUploadCompleteTcs = null;
            _currentUploadTransferId = null;
            _fileUploadCancellation?.Dispose();
            _fileUploadCancellation = null;
        }
    }

    private async Task SendFileDataWithRetries(byte[] fileBytes, string fileName)
    {
        const int maxRetries = 3;
        const int chunkSize = 32768; // 32KB chunks
        var uploadStartTime = DateTime.Now;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                var totalSent = 0;
                var lastProgressReport = 0;

                while (totalSent < fileBytes.Length)
                {
                    if (_fileUploadCancellation?.Token.IsCancellationRequested == true)
                        throw new OperationCanceledException();

                    var remaining = fileBytes.Length - totalSent;
                    var currentChunkSize = Math.Min(chunkSize, remaining);

                    await _socket!.SendAsync(
                        new ArraySegment<byte>(fileBytes, totalSent, currentChunkSize),
                        SocketFlags.None);

                    totalSent += currentChunkSize;

                    // Report progress
                    var progress = (totalSent * 100) / fileBytes.Length;
                    if (progress > lastProgressReport + 5) // Report every 5%
                    {
                        lastProgressReport = progress;
                        var speed = totalSent / (DateTime.Now - uploadStartTime).TotalSeconds;
                        _fileUploadProgressSubject.OnNext(new FileUploadProgressInfo(
                            fileName, progress, $"Uploading: {progress}% ({FormatFileSize((long)speed)}/s)"));
                    }

                    // Small delay to prevent overwhelming the network
                    if (currentChunkSize == chunkSize)
                        await Task.Delay(1);
                }

                _fileUploadProgressSubject.OnNext(new FileUploadProgressInfo(fileName, 100, "Upload complete, waiting for confirmation..."));
                return; // Success
            }
            catch (Exception ex) when (attempt < maxRetries)
            {
                _fileUploadProgressSubject.OnNext(new FileUploadProgressInfo(
                    fileName, 0, $"Retry {attempt}/{maxRetries} due to: {ex.Message}"));

                await Task.Delay(1000 * attempt); // Exponential backoff
            }
        }

        throw new Exception($"Failed to send file after {maxRetries} attempts");
    }

    public async Task DownloadFileAsync(int fileId, string savePath)
    {
        if (!IsConnected)
            return;

        try
        {
            // Get the file size from the pending transfers
            if (!_fileTransfers.TryGetValue(fileId, out var fileTransfer))
            {
                _errorSubject.OnNext($"File transfer info not found for ID: {fileId}");
                return;
            }

            _messagesSubject.OnNext($"Starting download of {fileTransfer.FileName} ({FormatFileSize(fileTransfer.FileSize)})...");

            // Set up file download expectation
            _fileDownloadTcs = new TaskCompletionSource<byte[]>();
            _expectedFileSize = fileTransfer.FileSize;
            _fileBuffer = new MemoryStream();
            _downloadStartTime = DateTime.Now;
            _lastProgressReport = 0;

            // Send download request
            await SendAsync($"#yy|{fileId}");

            // Calculate timeout based on file size (minimum 30 seconds, add 1 second per MB)
            var timeoutSeconds = Math.Max(30, 30 + (fileTransfer.FileSize / (1024 * 1024)));

            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
            {
                cts.Token.Register(() => _fileDownloadTcs?.TrySetCanceled());

                try
                {
                    var fileData = await _fileDownloadTcs.Task;

                    // Save the file
                    var directory = Path.GetDirectoryName(savePath);
                    if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    await File.WriteAllBytesAsync(savePath, fileData);
                    _fileTransfers.Remove(fileId);

                    var duration = DateTime.Now - _downloadStartTime;
                    _fileDownloadCompletedSubject.OnNext(new FileDownloadCompleted(
                        fileId, savePath, true,
                        $"File saved successfully to {savePath} ({duration.TotalSeconds:F1}s)"));
                }
                catch (OperationCanceledException)
                {
                    _fileDownloadCompletedSubject.OnNext(new FileDownloadCompleted(
                        fileId, savePath, false,
                        $"Download timeout after {timeoutSeconds} seconds"));
                }
            }
        }
        catch (Exception ex)
        {
            _errorSubject.OnNext($"Failed to download file: {ex.Message}");
            _fileDownloadCompletedSubject.OnNext(new FileDownloadCompleted(
                fileId, savePath, false, $"Download failed: {ex.Message}"));
        }
        finally
        {
            _fileDownloadTcs = null;
            _expectedFileSize = 0;
            _fileBuffer?.Dispose();
            _fileBuffer = new MemoryStream();
            _lastProgressReport = 0;
        }
    }

    private string FormatFileSize(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB" };
        double len = bytes;
        int order = 0;
        while (len >= 1024 && order < sizes.Length - 1)
        {
            order++;
            len = len / 1024;
        }
        return $"{len:0.##} {sizes[order]}";
    }

    public async Task DisconnectAsync()
    {
        if (!IsConnected)
            return;

        try
        {
            // Cancel any ongoing file transfers
            _fileUploadCancellation?.Cancel();

            await SendAsync("#endsession");
        }
        catch
        {
            // Ignore errors during disconnect
        }
        finally
        {
            await CleanupConnectionAsync();
        }
    }

    private async Task SendAsync(string message)
    {
        if (_socket == null || !IsConnected)
            return;

        var buffer = Encoding.Unicode.GetBytes(message);
        await _socket.SendAsync(buffer, SocketFlags.None);
    }

    private async Task SendAsync(byte[] data)
    {
        if (_socket == null || !IsConnected)
            return;

        await _socket.SendAsync(data, SocketFlags.None);
    }

    private async Task ListenAsync()
    {
        if (_socket == null || _cancellationTokenSource == null)
            return;

        var buffer = new byte[262144]; // 256KB buffer for better performance with large files

        try
        {
            while (IsConnected && !_cancellationTokenSource.Token.IsCancellationRequested)
            {
                var bytesReceived = await _socket.ReceiveAsync(buffer, SocketFlags.None, _cancellationTokenSource.Token);

                if (bytesReceived == 0)
                    break;

                // If we're expecting file data, collect it
                if (_fileDownloadTcs != null && _expectedFileSize > 0)
                {
                    // Add to file buffer
                    _fileBuffer.Write(buffer, 0, bytesReceived);

                    // Report progress for large downloads
                    if (_expectedFileSize > 1024 * 1024) // Files larger than 1MB
                    {
                        var progress = (int)((_fileBuffer.Length * 100) / _expectedFileSize);
                        if (progress > _lastProgressReport + 5) // Report every 5%
                        {
                            _lastProgressReport = progress;
                            var speed = _fileBuffer.Length / (DateTime.Now - _downloadStartTime).TotalSeconds;
                            _messagesSubject.OnNext($"Downloading: {progress}% ({FormatFileSize((long)speed)}/s)");
                        }
                    }

                    // Check if we have the complete file
                    if (_fileBuffer.Length >= _expectedFileSize)
                    {
                        // Extract exactly the expected file size
                        _fileBuffer.Position = 0;
                        var fileData = new byte[_expectedFileSize];
                        _fileBuffer.Read(fileData, 0, _expectedFileSize);

                        // Complete the download task
                        _fileDownloadTcs.TrySetResult(fileData);

                        // Handle any extra bytes (next command)
                        var extraBytes = (int)(_fileBuffer.Length - _expectedFileSize);
                        if (extraBytes > 0)
                        {
                            var extra = new byte[extraBytes];
                            _fileBuffer.Read(extra, 0, extraBytes);
                            _textBuffer.AddRange(extra);
                        }

                        // Reset file download state
                        _fileDownloadTcs = null;
                        _expectedFileSize = 0;
                        _fileBuffer = new MemoryStream();
                        _lastProgressReport = 0;
                    }
                }
                else
                {
                    // Regular message data - add to text buffer
                    for (int i = 0; i < bytesReceived; i++)
                    {
                        _textBuffer.Add(buffer[i]);
                    }
                }

                // Process any text messages
                if (_fileDownloadTcs == null && _textBuffer.Count > 0)
                {
                    ProcessTextMessages();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when cancellation is requested
        }
        catch (Exception ex)
        {
            _errorSubject.OnNext($"Connection error: {ex.Message}");
        }
        finally
        {
            await CleanupConnectionAsync();
        }
    }

    private void ProcessTextMessages()
    {
        // Convert buffer to string - ensure we have even number of bytes for Unicode
        var byteCount = _textBuffer.Count;
        if (byteCount % 2 != 0)
            byteCount--; // Keep the odd byte for next time

        if (byteCount == 0)
            return;

        var bytes = _textBuffer.Take(byteCount).ToArray();
        var text = Encoding.Unicode.GetString(bytes);

        // Find and process complete commands
        var processedBytes = 0;
        var index = 0;

        while (index < text.Length)
        {
            // Find command start
            var cmdStart = text.IndexOf('#', index);
            if (cmdStart == -1)
                break;

            // Find command end (next # or end of text)
            var cmdEnd = text.IndexOf('#', cmdStart + 1);

            if (cmdEnd == -1)
            {
                // Check if this looks like a complete command
                var remaining = text.Substring(cmdStart);
                if (IsCompleteCommand(remaining))
                {
                    ProcessServerCommand(remaining.Substring(1));
                    processedBytes = byteCount; // Processed all bytes
                }
                break;
            }
            else
            {
                // Process complete command
                var command = text.Substring(cmdStart + 1, cmdEnd - cmdStart - 1);
                ProcessServerCommand(command);
                processedBytes = Encoding.Unicode.GetByteCount(text.Substring(0, cmdEnd));
                index = cmdEnd;
            }
        }

        // Remove processed bytes from buffer
        if (processedBytes > 0)
        {
            _textBuffer.RemoveRange(0, processedBytes);
        }
    }

    private bool IsCompleteCommand(string text)
    {
        // Check if this looks like a complete command
        if (!text.Contains('|'))
            return text.StartsWith("#setnamesuccess") || text.StartsWith("#setnamefailed");

        var parts = text.Split('|');
        var cmd = parts[0].TrimStart('#');

        // Check known command patterns
        switch (cmd)
        {
            case "setnamesuccess":
            case "setnamefailed":
                return true;
            case "msg":
                return parts.Length >= 3;
            case "userlist":
                return parts.Length >= 2;
            case "gfile":
                return parts.Length >= 5;
            case "fileready":
            case "fileerror":
            case "filesuccess":
            case "fileprogress":
                return parts.Length >= 2;
            default:
                return false;
        }
    }

    private void ProcessServerCommand(string command)
    {
        try
        {
            // Filter out commands that contain binary data (corrupted)
            if (command.Length > 1000 || ContainsBinaryData(command))
            {
                Console.WriteLine($"Skipping corrupted command of length {command.Length}");
                return;
            }

            var parts = command.Split('|');
            var commandType = parts[0];

            switch (commandType)
            {
                case "setnamesuccess":
                    break;

                case "setnamefailed":
                    _errorSubject.OnNext("Username is already taken or invalid");
                    break;

                case "msg":
                    if (parts.Length >= 3)
                    {
                        var content = parts[1];
                        // Filter out messages with binary data
                        if (!ContainsBinaryData(content))
                        {
                            _messagesSubject.OnNext(content);
                        }
                    }
                    break;

                case "userlist":
                    if (parts.Length >= 2)
                    {
                        var usersList = parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
                        _usersSubject.OnNext(usersList);
                    }
                    break;

                case "gfile":
                    if (parts.Length >= 5)
                    {
                        var fileName = parts[1];
                        var from = parts[2];
                        var fileSize = int.Parse(parts[3]);
                        var fileId = int.Parse(parts[4]);

                        var fileTransfer = new FileTransferInfo(fileName, from, fileSize, fileId);
                        _fileTransfers[fileId] = fileTransfer;
                        _fileTransferSubject.OnNext(fileTransfer);
                    }
                    break;

                case "fileready":
                    if (parts.Length >= 2)
                    {
                        _currentUploadTransferId = parts[1];
                        Console.WriteLine($"[FILE] Received fileready with transfer ID: {_currentUploadTransferId}");
                        _fileUploadReadyTcs?.TrySetResult(true);
                    }
                    else
                    {
                        Console.WriteLine($"[FILE] Invalid fileready response: {command}");
                        _fileUploadReadyTcs?.TrySetResult(false);
                    }
                    break;

                case "filesuccess":
                    if (parts.Length >= 3)
                    {
                        var transferId = parts[1];
                        var fileHash = parts[2];

                        if (transferId == _currentUploadTransferId)
                        {
                            _fileUploadCompleteTcs?.TrySetResult(true);
                        }
                    }
                    break;

                case "fileprogress":
                    if (parts.Length >= 3)
                    {
                        var transferId = parts[1];
                        var progress = int.Parse(parts[2]);

                        if (transferId == _currentUploadTransferId)
                        {
                            _fileUploadProgressSubject.OnNext(new FileUploadProgressInfo("", progress, $"Server processing: {progress}%"));
                        }
                    }
                    break;

                case "fileerror":
                    if (parts.Length >= 3)
                    {
                        var transferId = parts[1];
                        var errorMessage = parts[2];

                        if (transferId == _currentUploadTransferId)
                        {
                            _fileUploadReadyTcs?.TrySetResult(false);
                            _fileUploadCompleteTcs?.TrySetResult(false);
                            _errorSubject.OnNext($"File transfer error: {errorMessage}");
                        }
                        else if (int.TryParse(transferId, out var fileId))
                        {
                            _fileDownloadCompletedSubject.OnNext(new FileDownloadCompleted(
                                fileId, "", false, $"Server error: {errorMessage}"));
                        }
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            _errorSubject.OnNext($"Error processing server message: {ex.Message}");
        }
    }

    private bool ContainsBinaryData(string text)
    {
        // Check for excessive non-printable characters that indicate binary data
        int nonPrintableCount = 0;
        foreach (char c in text)
        {
            if (char.IsControl(c) && c != '\n' && c != '\r' && c != '\t')
            {
                nonPrintableCount++;
                if (nonPrintableCount > 5) // Allow some control chars but not many
                    return true;
            }
            // Check for typical binary data patterns
            if (c == '\0' || c > 0xD7FF && c < 0xE000) // Null or surrogate pairs
                return true;
        }
        return false;
    }

    private async Task CleanupConnectionAsync()
    {
        _isConnected = false;

        // Cancel all pending operations
        _fileDownloadTcs?.TrySetCanceled();
        _fileUploadReadyTcs?.TrySetCanceled();
        _fileUploadCompleteTcs?.TrySetCanceled();
        _fileUploadCancellation?.Cancel();

        // Reset state
        _fileDownloadTcs = null;
        _fileUploadReadyTcs = null;
        _fileUploadCompleteTcs = null;
        _currentUploadTransferId = null;
        _expectedFileSize = 0;
        _fileBuffer?.Dispose();
        _fileTransfers.Clear();
        _textBuffer.Clear();
        _pendingFileUploads.Clear();

        _connectionStatusSubject.OnNext(false);

        try
        {
            _cancellationTokenSource?.Cancel();

            if (_listenerTask != null)
                await _listenerTask;

            _socket?.Close();
        }
        catch (Exception ex)
        {
            _errorSubject.OnNext($"Error during cleanup: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _ = Task.Run(async () => await CleanupConnectionAsync());

        _cancellationTokenSource?.Dispose();
        _fileUploadCancellation?.Dispose();
        _socket?.Dispose();
        _fileBuffer?.Dispose();

        _messagesSubject.Dispose();
        _usersSubject.Dispose();
        _fileTransferSubject.Dispose();
        _fileDownloadCompletedSubject.Dispose();
        _connectionStatusSubject.Dispose();
        _errorSubject.Dispose();
        _fileUploadProgressSubject.Dispose();
    }
}