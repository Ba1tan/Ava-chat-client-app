using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using ChatClient.Services;
using ReactiveUI;

namespace ChatClient.ViewModels;

public class MainWindowViewModel : ViewModelBase
{
    private readonly ChatService _chatService;
    private string _serverHost = "chat.nursnerv.uk";
    private string _serverPort = "2222";
    private string _username = "";
    private string _currentMessage = "";
    private string _privateMessageTarget = "";
    private string _privateMessage = "";
    private bool _isConnected;
    private bool _isConnecting;
    private string _connectionStatus = "Disconnected";
    private bool _isFileUploading = false;
    private string _fileUploadStatus = "";
    private Window? _parentWindow;

    public MainWindowViewModel()
    {
        _chatService = new ChatService();

        Messages = new ObservableCollection<string>();
        Users = new ObservableCollection<string>();
        PendingFileTransfers = new ObservableCollection<FileTransferViewModel>();

        // Initialize commands with proper CanExecute logic
        ConnectCommand = ReactiveCommand.CreateFromTask(ConnectAsync,
            this.WhenAnyValue(x => x.IsConnecting, x => x.IsConnected,
                (connecting, connected) => !connecting && !connected));

        DisconnectCommand = ReactiveCommand.CreateFromTask(DisconnectAsync,
            this.WhenAnyValue(x => x.IsConnected));

        SendMessageCommand = ReactiveCommand.CreateFromTask(SendMessageAsync,
            this.WhenAnyValue(x => x.IsConnected, x => x.CurrentMessage,
                (connected, message) => connected && !string.IsNullOrWhiteSpace(message)));

        SendPrivateMessageCommand = ReactiveCommand.CreateFromTask(SendPrivateMessageAsync,
            this.WhenAnyValue(x => x.IsConnected, x => x.PrivateMessageTarget, x => x.PrivateMessage,
                (connected, target, message) => connected && !string.IsNullOrWhiteSpace(target) && !string.IsNullOrWhiteSpace(message)));

        SendFileCommand = ReactiveCommand.CreateFromTask(SendFileAsync,
            this.WhenAnyValue(x => x.IsConnected, x => x.PrivateMessageTarget, x => x.IsFileUploading,
                (connected, target, uploading) => connected && !string.IsNullOrWhiteSpace(target) && !uploading));

        ClearMessagesCommand = ReactiveCommand.Create(ClearMessages);

        SelectUserCommand = ReactiveCommand.Create<string>(SelectUser);

        // Subscribe to chat service events
        _chatService.Messages.Subscribe(message =>
        {
            Messages.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
        });

        _chatService.Users.Subscribe(users =>
        {
            Users.Clear();
            foreach (var user in users.Where(u => !string.IsNullOrEmpty(u)))
                Users.Add(user);
        });

        _chatService.FileTransfers.Subscribe(fileTransfer =>
        {
            var ftViewModel = new FileTransferViewModel(fileTransfer, _chatService, this);
            PendingFileTransfers.Add(ftViewModel);
            Messages.Add($"[{DateTime.Now:HH:mm:ss}] [FILE] {fileTransfer.From} sent you: {fileTransfer.FileName} ({FileService.FormatFileSize(fileTransfer.FileSize)})");
        });

        _chatService.GetFileDownloadCompleted().Subscribe(downloadCompleted =>
        {
            // Find and remove the file transfer from pending list
            var fileTransfer = PendingFileTransfers.FirstOrDefault(ft => ft.FileId == downloadCompleted.FileId);
            if (fileTransfer != null)
            {
                PendingFileTransfers.Remove(fileTransfer);
            }

            if (downloadCompleted.Success)
            {
                Messages.Add($"[{DateTime.Now:HH:mm:ss}] [SYSTEM] {downloadCompleted.Message}");
            }
            else
            {
                Messages.Add($"[{DateTime.Now:HH:mm:ss}] [ERROR] {downloadCompleted.Message}");
            }
        });

        // Subscribe to file upload progress
        _chatService.FileUploadProgress.Subscribe(progress =>
        {
            IsFileUploading = progress.Percentage < 100;
            FileUploadStatus = progress.Status;

            if (progress.Percentage > 0 && progress.Percentage <= 100)
            {
                Messages.Add($"[{DateTime.Now:HH:mm:ss}] [UPLOAD] {progress.Status}");
            }
        });

        _chatService.ConnectionStatus.Subscribe(status =>
        {
            IsConnected = status;
            ConnectionStatus = status ? $"Connected as {Username}" : "Disconnected";

            if (!status)
            {
                Messages.Add($"[{DateTime.Now:HH:mm:ss}] [SYSTEM] Disconnected from server");
                IsFileUploading = false;
                FileUploadStatus = "";
            }
        });

        _chatService.Errors.Subscribe(error =>
        {
            Messages.Add($"[{DateTime.Now:HH:mm:ss}] [ERROR] {error}");

            // Reset upload state on errors
            if (error.Contains("file") || error.Contains("transfer"))
            {
                IsFileUploading = false;
                FileUploadStatus = "";
            }
        });
    }

    public ObservableCollection<string> Messages { get; }
    public ObservableCollection<string> Users { get; }
    public ObservableCollection<FileTransferViewModel> PendingFileTransfers { get; }

    public string ServerHost
    {
        get => _serverHost;
        set => this.RaiseAndSetIfChanged(ref _serverHost, value);
    }

    public string ServerPort
    {
        get => _serverPort;
        set => this.RaiseAndSetIfChanged(ref _serverPort, value);
    }

    public string Username
    {
        get => _username;
        set => this.RaiseAndSetIfChanged(ref _username, value);
    }

    public string CurrentMessage
    {
        get => _currentMessage;
        set => this.RaiseAndSetIfChanged(ref _currentMessage, value);
    }

    public string PrivateMessageTarget
    {
        get => _privateMessageTarget;
        set => this.RaiseAndSetIfChanged(ref _privateMessageTarget, value);
    }

    public string PrivateMessage
    {
        get => _privateMessage;
        set => this.RaiseAndSetIfChanged(ref _privateMessage, value);
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set => this.RaiseAndSetIfChanged(ref _isConnected, value);
    }

    public bool IsConnecting
    {
        get => _isConnecting;
        private set => this.RaiseAndSetIfChanged(ref _isConnecting, value);
    }

    public string ConnectionStatus
    {
        get => _connectionStatus;
        private set => this.RaiseAndSetIfChanged(ref _connectionStatus, value);
    }

    public bool IsFileUploading
    {
        get => _isFileUploading;
        private set => this.RaiseAndSetIfChanged(ref _isFileUploading, value);
    }

    public string FileUploadStatus
    {
        get => _fileUploadStatus;
        private set => this.RaiseAndSetIfChanged(ref _fileUploadStatus, value);
    }

    public ReactiveCommand<Unit, Unit> ConnectCommand { get; }
    public ReactiveCommand<Unit, Unit> DisconnectCommand { get; }
    public ReactiveCommand<Unit, Unit> SendMessageCommand { get; }
    public ReactiveCommand<Unit, Unit> SendPrivateMessageCommand { get; }
    public ReactiveCommand<Unit, Unit> SendFileCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearMessagesCommand { get; }
    public ReactiveCommand<string, Unit> SelectUserCommand { get; }

    public void SetParentWindow(Window window)
    {
        _parentWindow = window;
    }

    private async Task ConnectAsync()
    {
        if (string.IsNullOrWhiteSpace(Username))
        {
            Messages.Add($"[{DateTime.Now:HH:mm:ss}] [ERROR] Please enter a username");
            return;
        }

        IsConnecting = true;
        ConnectionStatus = "Connecting...";

        try
        {
            if (!int.TryParse(ServerPort, out int port) || port < 1 || port > 65535)
            {
                Messages.Add($"[{DateTime.Now:HH:mm:ss}] [ERROR] Invalid port number. Please enter a port between 1 and 65535.");
                return;
            }

            Messages.Add($"[{DateTime.Now:HH:mm:ss}] [SYSTEM] Connecting to {ServerHost}:{port}...");

            var connected = await _chatService.ConnectAsync(ServerHost, port);
            if (connected)
            {
                Messages.Add($"[{DateTime.Now:HH:mm:ss}] [SYSTEM] Connected! Setting username...");
                var usernameSet = await _chatService.SetUsernameAsync(Username);
                if (!usernameSet)
                {
                    await _chatService.DisconnectAsync();
                    Messages.Add($"[{DateTime.Now:HH:mm:ss}] [ERROR] Failed to set username - may already be taken");
                }
                else
                {
                    Messages.Add($"[{DateTime.Now:HH:mm:ss}] [SYSTEM] Successfully joined chat as {Username}");
                }
            }
            else
            {
                Messages.Add($"[{DateTime.Now:HH:mm:ss}] [ERROR] Failed to connect to server");
            }
        }
        catch (Exception ex)
        {
            Messages.Add($"[{DateTime.Now:HH:mm:ss}] [ERROR] Connection failed: {ex.Message}");
        }
        finally
        {
            IsConnecting = false;
        }
    }

    private async Task DisconnectAsync()
    {
        try
        {
            await _chatService.DisconnectAsync();
            Messages.Clear();
            Users.Clear();
            PendingFileTransfers.Clear();
            PrivateMessageTarget = "";
            IsFileUploading = false;
            FileUploadStatus = "";
        }
        catch (Exception ex)
        {
            Messages.Add($"[{DateTime.Now:HH:mm:ss}] [ERROR] Disconnect failed: {ex.Message}");
        }
    }

    private async Task SendMessageAsync()
    {
        if (string.IsNullOrWhiteSpace(CurrentMessage))
            return;

        try
        {
            await _chatService.SendMessageAsync(CurrentMessage);
            CurrentMessage = "";
        }
        catch (Exception ex)
        {
            Messages.Add($"[{DateTime.Now:HH:mm:ss}] [ERROR] Failed to send message: {ex.Message}");
        }
    }

    private async Task SendPrivateMessageAsync()
    {
        if (string.IsNullOrWhiteSpace(PrivateMessageTarget) || string.IsNullOrWhiteSpace(PrivateMessage))
            return;

        try
        {
            await _chatService.SendPrivateMessageAsync(PrivateMessageTarget, PrivateMessage);
            PrivateMessage = "";
        }
        catch (Exception ex)
        {
            Messages.Add($"[{DateTime.Now:HH:mm:ss}] [ERROR] Failed to send private message: {ex.Message}");
        }
    }

    private async Task SendFileAsync()
    {
        if (string.IsNullOrWhiteSpace(PrivateMessageTarget) || _parentWindow == null || IsFileUploading)
            return;

        try
        {
            var filePath = await FileService.PickFileAsync(_parentWindow);
            if (!string.IsNullOrEmpty(filePath))
            {
                var fileInfo = new FileInfo(filePath);

                IsFileUploading = true;
                FileUploadStatus = "Preparing file transfer...";

                Messages.Add($"[{DateTime.Now:HH:mm:ss}] [SYSTEM] Starting file transfer: {fileInfo.Name} ({FileService.FormatFileSize(fileInfo.Length)}) to {PrivateMessageTarget}...");

                await _chatService.SendFileAsync(PrivateMessageTarget, filePath);
            }
        }
        catch (Exception ex)
        {
            Messages.Add($"[{DateTime.Now:HH:mm:ss}] [ERROR] Failed to send file: {ex.Message}");
            IsFileUploading = false;
            FileUploadStatus = "";
        }
    }

    private void ClearMessages()
    {
        Messages.Clear();
        Messages.Add($"[{DateTime.Now:HH:mm:ss}] [SYSTEM] Messages cleared");
    }

    private void SelectUser(string username)
    {
        if (string.IsNullOrEmpty(username))
            return;

        if (username == Username)
        {
            Messages.Add($"[{DateTime.Now:HH:mm:ss}] [SYSTEM] Cannot send private message to yourself");
            return;
        }

        PrivateMessageTarget = username;
        Messages.Add($"[{DateTime.Now:HH:mm:ss}] [SYSTEM] Selected {username} for private messaging");
    }

    public Task RemoveFileTransfer(FileTransferViewModel fileTransfer)
    {
        PendingFileTransfers.Remove(fileTransfer);
        return Task.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _chatService?.Dispose();
        }
        base.Dispose(disposing);
    }
}

public class FileTransferViewModel : ViewModelBase
{
    private readonly ChatService.FileTransferInfo _fileTransfer;
    private readonly ChatService _chatService;
    private readonly MainWindowViewModel _mainViewModel;
    private bool _isDownloading;

    public FileTransferViewModel(ChatService.FileTransferInfo fileTransfer, ChatService chatService, MainWindowViewModel mainViewModel)
    {
        _fileTransfer = fileTransfer;
        _chatService = chatService;
        _mainViewModel = mainViewModel;

        DownloadCommand = ReactiveCommand.CreateFromTask(DownloadAsync,
            this.WhenAnyValue(x => x.IsDownloading).Select(x => !x));

        DismissCommand = ReactiveCommand.CreateFromTask(DismissAsync);
    }

    public string FileName => _fileTransfer.FileName;
    public string From => _fileTransfer.From;
    public int FileSize => _fileTransfer.FileSize;
    public int FileId => _fileTransfer.FileId;
    public string DisplayText => $"{FileName} from {From} ({FileService.FormatFileSize(FileSize)})";

    public bool IsDownloading
    {
        get => _isDownloading;
        private set => this.RaiseAndSetIfChanged(ref _isDownloading, value);
    }

    public ReactiveCommand<Unit, Unit> DownloadCommand { get; }
    public ReactiveCommand<Unit, Unit> DismissCommand { get; }

    private async Task DownloadAsync()
    {
        IsDownloading = true;

        try
        {
            // Use default downloads directory
            var downloadsPath = FileService.GetDefaultDownloadsPath();

            // Ensure the directory exists
            if (!Directory.Exists(downloadsPath))
            {
                Directory.CreateDirectory(downloadsPath);
            }

            var filePath = Path.Combine(downloadsPath, FileName);

            // Ensure unique filename if file already exists
            var counter = 1;
            var originalPath = filePath;
            while (File.Exists(filePath))
            {
                var nameWithoutExt = Path.GetFileNameWithoutExtension(originalPath);
                var extension = Path.GetExtension(originalPath);
                var directory = Path.GetDirectoryName(originalPath);
                filePath = Path.Combine(directory!, $"{nameWithoutExt}({counter}){extension}");
                counter++;
            }

            _mainViewModel.Messages.Add($"[{DateTime.Now:HH:mm:ss}] [SYSTEM] Downloading {FileName} to {filePath}...");

            await _chatService.DownloadFileAsync(_fileTransfer.FileId, filePath);

            // Note: The actual download completion message will be sent by ChatService
            // when the file data is received and saved
        }
        catch (Exception ex)
        {
            _mainViewModel.Messages.Add($"[{DateTime.Now:HH:mm:ss}] [ERROR] Download failed: {ex.Message}");
        }
        finally
        {
            IsDownloading = false;
        }
    }

    private Task DismissAsync()
    {
        return _mainViewModel.RemoveFileTransfer(this);
    }
}