using System.Diagnostics;
using System.IO;
using CadenceStudio.Core.Models;

namespace CadenceStudio.App.Services;

public sealed record TelegramShareResult(bool Success, string Message);

public static class TelegramDesktopShareService
{
    public static TelegramShareResult Open(Track? track)
    {
        if (track is null || string.IsNullOrWhiteSpace(track.FilePath))
            return new(false, "Select a song before sharing.");

        string filePath;
        try
        {
            if (!Path.IsPathFullyQualified(track.FilePath))
                return new(false, "The song does not have an absolute file path.");

            filePath = Path.GetFullPath(track.FilePath);

            if (!File.Exists(filePath))
                return new(false, "The selected audio file is missing or unavailable.");
        }
        catch (Exception ex) when (ex is ArgumentException
            or IOException or UnauthorizedAccessException
            or NotSupportedException)
        {
            return new(false, $"Cannot access the selected audio file: {ex.Message}");
        }

        var telegram = FindTelegramExecutable();
        if (telegram is null)
            return new(false, "Telegram Desktop was not found. Install or open Telegram Desktop first.");

        try
        {
            var start = new ProcessStartInfo(telegram)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(telegram)!
            };

            // ArgumentList handles spaces and Unicode without manual quoting.
            start.ArgumentList.Add("-sendpath");
            start.ArgumentList.Add(filePath);

            using var process = Process.Start(start);
            if (process is null)
                return new(false, "Telegram Desktop could not be launched.");

            return new(true, $"Opened Telegram for {track.Title}. Choose a chat and confirm Send.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
            or IOException or UnauthorizedAccessException
            or InvalidOperationException)
        {
            return new(false, $"Telegram Desktop could not open: {ex.Message}");
        }
    }

    private static string? FindTelegramExecutable()
    {
        foreach (var process in Process.GetProcessesByName("Telegram"))
        {
            using (process)
            {
                try
                {
                    var path = process.MainModule?.FileName;
                    if (path is not null && File.Exists(path))
                        return path;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                    or InvalidOperationException or UnauthorizedAccessException)
                {
                    // A running process may deny access to its executable path.
                }
            }
        }

        var candidates = new[]
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Telegram Desktop", "Telegram.exe"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Telegram Desktop", "Telegram.exe"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Telegram Desktop", "Telegram.exe")
        };

        return candidates.FirstOrDefault(File.Exists);
    }
}