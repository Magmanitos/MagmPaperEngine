using System.Diagnostics;

namespace MagmPaper.Windows;

internal sealed class WindowsAppearanceLifetime(string directory, bool watch = true)
{
    private readonly string ownerFile = Path.Combine(directory, "windows-appearance-owner");
    private readonly object gate = new();
    private EventWaitHandle? restored;
    private Process? watchdog;
    private bool started;
    internal WindowsThemeSettings Theme { get; } = new(directory: directory);
    internal WindowsWindowPalette Palette { get; } = new(directory);
    internal bool HasPending => File.Exists(ownerFile) || Palette.HasBackup || Theme.HasChanges || File.Exists(SystemSettings.SessionPath(directory));

    internal bool RecoverPrevious()
    {
        bool legacyPalette = !File.Exists(ownerFile) && Palette.IsApplied();
        Restore();
        return legacyPalette;
    }

    internal void Begin()
    {
        lock (gate) BeginLocked();
    }

    private void BeginLocked()
    {
        if (started) return;
        RestoreLocked();
        var token = Guid.NewGuid().ToString("N");
        DataFiles.Replace(ownerFile, token);
        try
        {
            if (watch)
            {
                restored = new EventWaitHandle(false, EventResetMode.ManualReset, "Local\\MagmPaper.Colors." + token);
                var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "taskbar", "MagmTaskbarHost.exe"))
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
                };
                start.ArgumentList.Add("--watch-colors");
                start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                start.ArgumentList.Add(token);
                watchdog = Process.Start(start) ?? throw new IOException("Не удалось запустить восстановление оформления Windows.");
                if (watchdog.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult() != "watching")
                    throw new IOException("Служба восстановления оформления Windows не ответила.");
            }
            started = true;
        }
        catch
        {
            restored?.Set();
            restored?.Dispose();
            restored = null;
            watchdog?.Dispose();
            watchdog = null;
            File.Delete(ownerFile);
            throw;
        }
    }

    internal bool IsOwnedBy(string token) => File.Exists(ownerFile) && File.ReadAllText(ownerFile, DataFiles.Utf8) == token;

    internal void Restore()
    {
        lock (gate) RestoreLocked();
    }

    private void RestoreLocked()
    {
        try { SystemSettings.RestoreSession(directory); }
        finally
        {
            try { Palette.Restore(); }
            finally { Theme.Restore(); }
        }
        File.Delete(ownerFile);
        restored?.Set();
        restored?.Dispose();
        restored = null;
        if (watchdog is not null)
        {
            _ = watchdog.WaitForExit(2000);
            watchdog.Dispose();
            watchdog = null;
        }
        started = false;
    }
}
