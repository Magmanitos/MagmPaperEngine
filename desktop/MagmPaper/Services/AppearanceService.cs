using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace MagmPaper.Services;

internal sealed class AppearanceService : IAsyncDisposable
{
    private readonly string directory, file;
    private readonly SemaphoreSlim serial = new(1);
    private TaskCompletionSource? acknowledgment;
    private Process? process, stoppingChild;
    private Task stopping = Task.CompletedTask;
    private readonly CancellationTokenSource lifetime = new();
    private (int Id, AppearanceSettings Settings)? requested;
    private AppearanceSettings? applied;
    private int sequence;
    private string? loadError, stopError, lastNativeEvent;
    private volatile bool terminating;
    public AppearanceSettings Settings { get; private set; } = new();
    public WallpaperColors? MatchedColors { get; private set; }
    public bool Active => applied?.Enabled == true;
    public TaskbarIconEffect ActiveEffect => applied?.Effect ?? TaskbarIconEffect.Off;
    public bool Connecting { get; private set; }
    public bool Applying { get; private set; }
    public string? Error { get; private set; }
    public event Action? Changed;
    public bool Available => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "taskbar", "MagmTaskbarHost.exe")) &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "taskbar", "MagmTaskbar.dll"));
    public AppearanceService(string directory)
    {
        this.directory = directory; file = Path.Combine(directory, "taskbar-appearance.json");
        try { if (File.Exists(file)) Settings = DataFiles.Read<AppearanceSettings>(file).Validate(); }
        catch { Error = loadError = "Не удалось прочитать taskbar-appearance.json. Исходный файл сохранён."; }
    }
    private sealed class ModuleFailure(string message, bool transient = false) : IOException(message)
    {
        internal bool Transient => transient;
    }

    private static ModuleFailure NativeError(JsonElement result)
    {
        int code = result.GetProperty("code").GetInt32();
        int stage = result.TryGetProperty("failureStage", out var value) ? value.GetInt32() : 0;
        string detail = code < 0 ? $"0x{unchecked((uint)code):X8}" : code.ToString();
        string message = code switch
        {
            50 or unchecked((int)0x80004002) => "На этой сборке Windows не найдена совместимая XAML-панель задач.",
            5 or unchecked((int)0x80070005) => "Windows запретила подключение модуля оформления к панели задач.",
            21 => "Проводник Windows ещё не запустил панель задач.",
            258 or 1460 => "Проводник Windows не подтвердил изменение панели задач вовремя.",
            1237 => "Проводник Windows пока удерживает другой размер панели.",
            _ => stage switch
            {
                1 => $"Windows отклонила оформление элементов панели (код {detail}).",
                2 => $"Windows не подтвердила размер или положение панели (код {detail}).",
                3 => $"Не удалось полностью восстановить оформление Windows (код {detail}).",
                _ => $"Модуль панели не подтвердил изменение (код {detail})."
            }
        };
        return new ModuleFailure(message, transient: code is 21 or 258 or 1460);
    }

    internal string DiagnosticReport()
    {
        string state = Connecting ? "connecting" : Active ? "styled" : ActiveEffect != TaskbarIconEffect.Off ? "animating" : "inactive";
        return $"Taskbar: {state}; icon effect: {ActiveEffect}\nLast taskbar message: {lastNativeEvent ?? "none"}\nTaskbar error: {Error ?? "none"}";
    }

    private string Cache()
    {
        string[] names = ["MagmTaskbarHost.exe", "MagmTaskbar.dll"];
        var contents = names.Select(name => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "taskbar", name))).ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var bytes in contents) hash.AppendData(bytes);
        var destination = Path.Combine(directory, "NativeModules", Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()[..24]);
        Directory.CreateDirectory(destination);
        for (int i = 0; i < names.Length; i++)
        {
            var path = Path.Combine(destination, names[i]);
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(contents[i])) continue;
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, contents[i]);
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(contents[i])) throw new IOException("Копия модуля панели повреждена. Исходные файлы приложения не изменены.");
        }
        return Path.Combine(destination, names[0]);
    }
    private static bool UsesModule(AppearanceSettings settings) => settings.Enabled || settings.Effect != TaskbarIconEffect.Off;

    private async Task<Process> StartAsync()
    {
        await stopping;
        lifetime.Token.ThrowIfCancellationRequested();
        if (process is { HasExited: false } running) return running;
        if (process is not null) await ShutdownAsync();
        if (!Available) throw new ModuleFailure("Нужна полная сборка MagmPaper для Windows 11 x64 с модулем панели.");
        foreach (var name in new[] { "taskbar-icon-size", "windows-11-taskbar-styler" })
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Windhawk\Engine\Mods\" + name);
            if (key?.GetValue("Disabled") is int value && value == 0)
                throw new ModuleFailure("Отключите моды размеров и оформления панели в Windhawk перед включением оформления MagmPaper.");
        }
        string executable = await Task.Run(Cache, lifetime.Token);
        lifetime.Token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false)
        };
        info.ArgumentList.Add("--parent");
        info.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var child = Process.Start(info) ?? throw new ModuleFailure("Не удалось запустить модуль панели задач.");
        process = child;
        stopError = null;
        _ = ReadAsync(child);
        _ = child.StandardError.ReadToEndAsync();
        return child;
    }

    private async Task ReadAsync(Process child)
    {
        ModuleFailure? failure = null;
        try
        {
            while (await child.StandardOutput.ReadLineAsync() is { } line)
            {
                if (!ReferenceEquals(process, child)) break;
                if (line.Length > 65536) throw new InvalidDataException("Слишком длинный ответ модуля панели.");
                using var data = JsonDocument.Parse(line);
                var root = data.RootElement;
                lastNativeEvent = line;
                int id = root.GetProperty("sequence").GetInt32();
                switch (root.GetProperty("event").GetString())
                {
                    case "connecting":
                        if (ReferenceEquals(stoppingChild, child)) break;
                        Connecting = true;
                        applied = null;
                        Changed?.Invoke();
                        break;
                    case "applied":
                        if (ReferenceEquals(stoppingChild, child) || requested is not { } sent || sent.Id != id) break;
                        Connecting = false;
                        applied = sent.Settings;
                        if (acknowledgment is { } acknowledged) acknowledged.TrySetResult();
                        else Error = null;
                        Changed?.Invoke();
                        break;
                    case "error":
                        if (ReferenceEquals(stoppingChild, child)) break;
                        failure = NativeError(root);
                        Connecting = false;
                        if ((id == 0 || requested?.Id == id) && acknowledgment is { } rejected) rejected.TrySetException(failure);
                        else if (id == 0 || requested?.Id == id)
                        {
                            applied = null;
                            Error = failure.Message;
                            _ = ShutdownAsync();
                        }
                        Changed?.Invoke();
                        break;
                    case "stopped":
                        if (root.GetProperty("code").GetInt32() != 0)
                            stopError = "Проводник Windows не подтвердил возврат исходного оформления панели.";
                        break;
                }
            }
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            Diagnostics.Trace(error.Message);
            failure = new ModuleFailure("Модуль панели задач вернул некорректный ответ или потерял связь.", transient: true);
        }
        finally
        {
            if (ReferenceEquals(process, child) && !ReferenceEquals(stoppingChild, child))
            {
                failure ??= new ModuleFailure("Связь с модулем панели задач прервалась.", transient: true);
                acknowledgment?.TrySetException(failure);
                applied = null;
                Connecting = false;
                Error = failure.Message;
                _ = ShutdownAsync();
                Changed?.Invoke();
            }
        }
    }

    private async Task SendAsync(AppearanceSettings settings, int seconds = 17)
    {
        var child = await StartAsync();
        int id = ++sequence;
        requested = (id, settings);
        var request = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        acknowledgment = request;
        try
        {
            await child.StandardInput.WriteLineAsync(settings.Encode(id).AsMemory(), lifetime.Token);
            await child.StandardInput.FlushAsync(lifetime.Token);
            await request.Task.WaitAsync(TimeSpan.FromSeconds(seconds), lifetime.Token);
        }
        catch (TimeoutException error)
        {
            Diagnostics.Trace(error.Message);
            throw new ModuleFailure("Модуль оформления не получил ответ от панели Windows.", transient: true);
        }
        catch (IOException error) when (error is not ModuleFailure)
        {
            Diagnostics.Trace(error.Message);
            throw new ModuleFailure("Связь с модулем панели задач прервалась.", transient: true);
        }
        finally { acknowledgment = null; }
    }

    private async Task ApplyToModuleAsync(AppearanceSettings settings)
    {
        try { await SendAsync(settings); }
        catch (ModuleFailure error) when (error.Transient && !terminating)
        {
            await ShutdownAsync();
            await Task.Delay(250, lifetime.Token);
            await SendAsync(settings);
        }
    }

    public async Task ApplyAsync(AppearanceSettings next, WallpaperColors? palette = null)
    {
        next.Validate();
        await serial.WaitAsync(lifetime.Token);
        var previous = applied;
        var previousProcess = process;
        bool changedModule = false;
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            if (loadError is not null) throw new InvalidDataException(loadError);
            var effective = next.WithWallpaperColors(palette);
            Applying = true;
            Changed?.Invoke();
            if (UsesModule(next))
            {
                if (effective != applied || Error is not null)
                {
                    changedModule = true;
                    await ApplyToModuleAsync(effective);
                }
            }
            else if (process is not null || !stopping.IsCompleted)
            {
                changedModule = true;
                await ShutdownAsync();
                if (stopError is not null) throw new ModuleFailure(stopError);
            }
            lifetime.Token.ThrowIfCancellationRequested();
            if (Settings != next || !File.Exists(file)) await Task.Run(() => DataFiles.Write(file, next));
            Settings = next;
            MatchedColors = palette;
            Error = null;
        }
        catch (Exception failure)
        {
            if (!terminating)
            {
                if (changedModule)
                {
                    if (failure is not ModuleFailure { Transient: true } && previous is not null &&
                        ReferenceEquals(process, previousProcess) && previousProcess is { HasExited: false } && stopping.IsCompleted)
                    {
                        try { await SendAsync(previous, seconds: 5); }
                        catch { await ShutdownAsync(); }
                    }
                    else await ShutdownAsync();
                }
                Error = failure is TimeoutException ? "Панель задач не подтвердила изменение вовремя." : failure.Message;
            }
            throw;
        }
        finally
        {
            Applying = false;
            serial.Release();
            Changed?.Invoke();
        }
    }

    public async Task RestoreOnStartAsync(WallpaperColors? palette = null)
    {
        if (UsesModule(Settings) && loadError is null)
            try { await ApplyAsync(Settings, palette); } catch { }
    }

    public Task ShutdownAsync(bool final = false)
    {
        if (final && !terminating)
        {
            terminating = true;
            lifetime.Cancel();
        }
        if (!stopping.IsCompleted || process is null) return stopping;
        stoppingChild = process;
        return stopping = StopAsync(process);
    }

    private async Task StopAsync(Process child)
    {
        acknowledgment?.TrySetCanceled();
        try
        {
            child.StandardInput.Close();
            try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6)); }
            catch (TimeoutException)
            {
                stopError = "Проводник Windows не завершил восстановление панели вовремя.";
                child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            }
            if (child.ExitCode == 6) stopError ??= "Проводник Windows не подтвердил возврат исходного оформления панели.";
        }
        catch (InvalidOperationException) { }
        catch (Exception error) when (error is IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            Diagnostics.Trace(error.Message);
            stopError ??= "Не удалось завершить модуль панели задач.";
        }
        finally
        {
            process = null;
            stoppingChild = null;
            requested = null;
            applied = null;
            Connecting = false;
            child.Dispose();
            Changed?.Invoke();
        }
    }

    public async ValueTask DisposeAsync() => await ShutdownAsync(final: true);
}
