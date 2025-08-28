using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace ChatClient.Services;

public static class FileService
{
    public static async Task<string?> PickFileAsync(Window parent)
    {
        try
        {
            var storageProvider = parent.StorageProvider;

            if (!storageProvider.CanOpen)
                return null;

            var files = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select file to send",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("All Files") { Patterns = new[] { "*.*" } },
                    new FilePickerFileType("Images") { Patterns = new[] { "*.jpg", "*.jpeg", "*.png", "*.gif", "*.bmp" } },
                    new FilePickerFileType("Documents") { Patterns = new[] { "*.txt", "*.pdf", "*.doc", "*.docx" } },
                    new FilePickerFileType("Archives") { Patterns = new[] { "*.zip", "*.rar", "*.7z" } }
                }
            });

            if (files.Count > 0)
            {
                return files[0].Path.LocalPath;
            }
        }
        catch (Exception ex)
        {
            // Handle error appropriately
            Console.WriteLine($"File picker error: {ex.Message}");
        }

        return null;
    }

    public static async Task<string?> PickSaveLocationAsync(Window parent, string suggestedFileName)
    {
        try
        {
            var storageProvider = parent.StorageProvider;

            if (!storageProvider.CanSave)
                return null;

            var file = await storageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save file as...",
                SuggestedFileName = suggestedFileName,
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("All Files") { Patterns = new[] { "*.*" } }
                }
            });

            return file?.Path.LocalPath;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Save file picker error: {ex.Message}");
        }

        return null;
    }

    public static async Task<bool> SaveFileAsync(string filePath, byte[] data)
    {
        try
        {
            // Ensure directory exists
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllBytesAsync(filePath, data);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error saving file: {ex.Message}");
            return false;
        }
    }

    public static string GetDefaultDownloadsPath()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userProfile, "Downloads", "ChatClient");
    }

    public static string FormatFileSize(long bytes)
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