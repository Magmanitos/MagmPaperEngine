using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;
using Microsoft.Win32;

namespace MagmPaper.Windows;

internal sealed record NativeTaskbarSettings(int Alignment, int Search, bool TaskView, bool Widgets, bool? AutoHide);
internal sealed record LegacySizes(int Height = 48, int Icon = 24, int Button = 44, int SmallIcon = 16, int SmallButton = 32);

internal sealed class SystemSettings
{
    internal const string StartupName = "com.magmanitos.magmpaper";
    private const string Advanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string SearchKey = @"Software\Microsoft\Windows\CurrentVersion\Search";
    private const string Mod = @"SOFTWARE\Windhawk\Engine\Mods\taskbar-icon-size";
    private readonly string file;
    private readonly string preferencesFile, sessionFile;
    private readonly JsonObject backup;
    private readonly JsonObject preferences;
    private static readonly Dictionary<string, (string Key, string Value, int Default, string Label)> Keys = new()
    {
        ["alignment"] = (Advanced, "TaskbarAl", 1, "Расположение кнопок"), ["search"] = (SearchKey, "SearchboxTaskbarMode", 2, "Поиск"),
        ["taskView"] = (Advanced, "ShowTaskViewButton", 1, "Представление задач"), ["widgets"] = (Advanced, "TaskbarDa", 1, "Виджеты")
    };
    private static readonly string[] SizeKeys = ["TaskbarHeight", "IconSize", "TaskbarButtonWidth", "IconSizeSmall", "TaskbarButtonWidthSmall"];
    public SystemSettings(string directory)
    {
        file = Path.Combine(directory, "taskbar-backup.json");
        preferencesFile = Path.Combine(directory, "taskbar-behavior.json");
        sessionFile = SessionPath(directory);
        backup = File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file, DataFiles.Utf8))!.AsObject() : new() { ["native"] = new JsonObject(), ["sizes"] = null };
        if (backup["native"] is not JsonObject native) throw new InvalidDataException("Повреждена резервная копия панели; файл сохранён.");
        foreach (var item in native) ValidateValue(item.Key, item.Value);
        if (backup["sizes"] is not null) ValidateLegacyBackup(backup["sizes"]!.AsObject());
        preferences = ReadObject(preferencesFile);
        foreach (var item in preferences) ValidateValue(item.Key, item.Value);
    }
    internal static string SessionPath(string directory) => Path.Combine(directory, "taskbar-behavior-session.json");
    private static JsonObject ReadObject(string path) => File.Exists(path)
        ? JsonNode.Parse(File.ReadAllText(path, DataFiles.Utf8))!.AsObject() : new();
    private static void ValidateValue(string key, JsonNode? value)
    {
        if (key == "autoHide") { _ = value!.GetValue<bool>(); return; }
        if (!Keys.ContainsKey(key) || value is not null && value.Deserialize<long>() is < 0 or > uint.MaxValue)
            throw new InvalidDataException("Повреждена резервная копия панели; файл сохранён.");
    }
    private static JsonNode? Read(string key)
    {
        if (key == "autoHide") return JsonValue.Create((AppBar(4) & 1) != 0);
        var spec = Keys[key]; using var registry = Registry.CurrentUser.OpenSubKey(spec.Key);
        var value = registry?.GetValue(spec.Value);
        return value is int number ? JsonValue.Create(unchecked((uint)number)) : null;
    }
    private static void Write(string key, JsonNode? value)
    {
        if (key == "autoHide") { var flags = AppBar(4); AppBar(10, value!.GetValue<bool>() ? flags | 1 : flags & ~1u); return; }
        var spec = Keys[key]; using var registry = Registry.CurrentUser.CreateSubKey(spec.Key, true);
        if (value is null) registry.DeleteValue(spec.Value, false);
        else registry.SetValue(spec.Value, unchecked((int)value.Deserialize<uint>()), RegistryValueKind.DWord);
    }
    private static uint AppBar(uint message, uint value = 0)
    {
        var window = Win32.FindWindow("Shell_TrayWnd", null);
        if (window == 0 || Win32.SendMessageTimeout(window, 0, 0, 0, 0x22, 300, out _) == 0)
            throw new IOException("Панель задач Windows сейчас не отвечает.");
        var data = new Win32.AppBarData { Size = (uint)Marshal.SizeOf<Win32.AppBarData>(), Window = window, Param = (nint)value };
        return (uint)Win32.SHAppBarMessage(message, ref data);
    }
    public NativeTaskbarSettings ReadTaskbar()
    {
        bool? autoHide;
        try { autoHide = Read("autoHide")!.GetValue<bool>(); }
        catch (IOException) { autoHide = null; }
        return new((int)(Read("alignment")?.GetValue<uint>() ?? 1), (int)(Read("search")?.GetValue<uint>() ?? 2),
            (Read("taskView")?.GetValue<uint>() ?? 1) != 0, (Read("widgets")?.GetValue<uint>() ?? 1) != 0, autoHide);
    }
    public bool CanRestoreLegacy => backup["sizes"] is not null;
    private void Persist() => DataFiles.Replace(file, backup.ToJsonString(DataFiles.Json));
    private static void SaveObject(string path, JsonObject values)
    {
        if (values.Count == 0) File.Delete(path);
        else DataFiles.Replace(path, values.ToJsonString(DataFiles.Json));
    }
    private static string Failure(string key, Exception error) => $"{(key == "autoHide" ? "Скрытие панели" : Keys[key].Label)}: " +
        (error is UnauthorizedAccessException || error is System.Security.SecurityException ? "Windows запретила изменение. Используйте «Открыть параметры Windows»." : error.Message);
    private static bool Confirm(string key, JsonNode? expected)
    {
        if (key == "autoHide")
        {
            // AppBar acknowledges the request before Explorer finishes moving
            // the bar. Let it process the change on its own thread.
            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (JsonNode.DeepEquals(Read(key), expected)) return true;
                Thread.Sleep(50);
            }
        }
        return JsonNode.DeepEquals(Read(key), expected);
    }
    public Task<string> ApplyAsync(string key, JsonNode value, Action begin) => RunOnShellApartmentAsync(() =>
    {
        begin();
        var session = ReadObject(sessionFile);
        if (Apply(key, value, session) && key != "autoHide") Notify();
        preferences[key] = value.DeepClone();
        SaveObject(preferencesFile, preferences);
        return "Настройка применяется во время работы MagmPaper.";
    });

    public Task ApplyOnStartAsync(Action begin) => preferences.Count == 0 ? Task.CompletedTask : RunOnShellApartmentAsync(() =>
    {
        begin();
        var session = ReadObject(sessionFile);
        bool changed = false;
        var failures = new List<string>();
        foreach (var item in preferences)
        {
            try { changed |= Apply(item.Key, item.Value, session) && item.Key != "autoHide"; }
            catch (IOException error) { failures.Add(error.Message); }
        }
        if (changed) Notify();
        if (failures.Count > 0) throw new IOException(string.Join(" ", failures));
        return "";
    });

    public Task<string> RestoreAsync() => RunOnShellApartmentAsync(Restore);

    private static Task<string> RunOnShellApartmentAsync(Func<string> action)
    {
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { result.SetResult(action()); }
            catch (Exception error) { result.SetException(error); }
        }) { IsBackground = true, Name = "MagmPaper desktop layout" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static void Change(string key, JsonNode? value)
    {
        using var layout = key == "autoHide" && value!.GetValue<bool>() ? DesktopIconLayout.Capture() : null;
        var work = layout is null ? default : Win32.PrimaryMonitor().Work.Area;
        Write(key, value);
        if (!Confirm(key, value)) throw new IOException("Windows не подтвердила изменение.");
        if (key != "autoHide") return;

        // ABM_SETSTATE already notifies the shell. Notify its taskbars directly
        // so the optional appearance module also drops its reserved work area.
        Notify();
        layout?.RestoreAfterLayout(work);
    }

    internal static void RestoreSession(string directory)
    {
        var path = SessionPath(directory);
        if (File.Exists(path)) RunOnShellApartmentAsync(() =>
        {
            RestoreSessionFile(path);
            return "";
        }).GetAwaiter().GetResult();
    }

    private static bool TryGetOwnedChange(JsonObject? change, JsonNode? current) => change is not null &&
        (JsonNode.DeepEquals(current, change["applied"]) || JsonNode.DeepEquals(current, change["previous"]));

    private bool Apply(string key, JsonNode? value, JsonObject session)
    {
        var current = Read(key);
        if (JsonNode.DeepEquals(current, value) || current is null && value is not null &&
            JsonNode.DeepEquals(JsonValue.Create(Keys[key].Default), value)) return false;

        var entry = session[key]?.AsObject();
        session[key] = new JsonObject
        {
            ["original"] = (TryGetOwnedChange(entry, current) ? entry!["original"] : current)?.DeepClone(),
            ["previous"] = current?.DeepClone(),
            ["applied"] = value?.DeepClone()
        };
        try
        {
            SaveObject(sessionFile, session);
            Change(key, value);
        }
        catch (Exception error)
        {
            try
            {
                if (!JsonNode.DeepEquals(Read(key), current)) Change(key, current);
                session[key] = entry;
                if (entry is null) session.Remove(key);
                SaveObject(sessionFile, session);
            }
            catch { /* Keep the backup if Explorer has not confirmed the rollback. */ }
            throw new IOException(Failure(key, error), error);
        }
        return true;
    }

    private static void RestoreSessionFile(string path)
    {
        var session = ReadObject(path);
        foreach (var item in session)
        {
            var entry = item.Value!.AsObject();
            foreach (string name in new[] { "original", "previous", "applied" })
            {
                if (!entry.ContainsKey(name)) throw new InvalidDataException("Повреждена резервная копия панели; файл сохранён.");
                ValidateValue(item.Key, entry[name]);
            }
        }
        RestoreValues(session, item =>
        {
            var current = Read(item.Key);
            var entry = item.Value!.AsObject();
            if (!TryGetOwnedChange(entry, current) || JsonNode.DeepEquals(current, entry["original"])) return false;
            Change(item.Key, entry["original"]);
            return true;
        }, () => SaveObject(path, session));
    }

    private string Restore()
    {
        preferences.Clear();
        SaveObject(preferencesFile, preferences);
        RestoreSessionFile(sessionFile);
        var original = backup["native"]!.AsObject();
        if (original.Count != 0) RestoreValues(original, item =>
        {
            if (JsonNode.DeepEquals(Read(item.Key), item.Value)) return false;
            Change(item.Key, item.Value);
            return true;
        }, Persist);
        return "Исходные настройки поведения возвращены.";
    }

    private static void RestoreValues(JsonObject values, Func<KeyValuePair<string, JsonNode?>, bool> restore, Action save)
    {
        var failures = new List<string>();
        bool changed = false;
        foreach (var item in values.ToArray())
        {
            try
            {
                changed |= restore(item) && item.Key != "autoHide";
                values.Remove(item.Key);
            }
            catch (Exception error) { failures.Add(Failure(item.Key, error)); }
        }
        if (changed) Notify();
        save();
        if (failures.Count > 0) throw new IOException(string.Join(" ", failures));
    }
    private static void Notify()
    {
        foreach (string name in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
            for (nint bar = 0; (bar = Win32.FindWindowEx(0, bar, name, null)) != 0;)
                Win32.Broadcast(bar, 0x1a, 0, "TraySettings", 0x22, 150, out _);
    }
    public static bool StartupEnabled { get => ReadStartup(StartupName); set => WriteStartup(StartupName, value); }
    internal static bool ReadStartup(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        using var approved = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run");
        var bytes = approved?.GetValue(name) as byte[];
        return key?.GetValue(name) is string value && value.Length > 0 && !(bytes is { Length: > 0 } && bytes[0] is 3 or 7);
    }
    internal static void WriteStartup(string name, bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (enabled)
        {
            key.SetValue(name, $"\"{Environment.ProcessPath}\" --autostart", RegistryValueKind.String);
            using var approved = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", true);
            approved?.DeleteValue(name, false);
        }
        else key.DeleteValue(name, false);
        if (ReadStartup(name) != enabled) throw new IOException("Windows не подтвердила автозапуск. Проверьте параметры автозагрузки Windows.");
    }
    public static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    public bool LegacyAvailable { get { using var key = Registry.LocalMachine.OpenSubKey(Mod); return key?.GetValue("Disabled") is int d && d == 0; } }
    public LegacySizes ReadLegacy()
    {
        using var key = Registry.LocalMachine.OpenSubKey(Mod + @"\Settings");
        int[] fallback = [48, 24, 44, 16, 32]; var values = SizeKeys.Select((name, i) => key?.GetValue(name) as int? ?? fallback[i]).ToArray();
        return new(values[0], values[1], values[2], values[3], values[4]);
    }
    private static void ValidateLegacyBackup(JsonObject values)
    {
        foreach (var item in values) if (!SizeKeys.Contains(item.Key) || item.Value is not null && item.Value.Deserialize<long>() is < 0 or > uint.MaxValue) throw new InvalidDataException("Повреждены резервные размеры панели.");
    }
    public async Task ApplyLegacyAsync(LegacySizes sizes, bool restore = false)
    {
        if (!LegacyAvailable) throw new IOException("Включите прежний мод размеров Windhawk для этой операции.");
        int[] input = [sizes.Height, sizes.Icon, sizes.Button, sizes.SmallIcon, sizes.SmallButton];
        int[] min = [32, 16, 28, 16, 24], max = [96, 64, 100, 32, 64];
        if (!restore && (input.Where((n, i) => n < min[i] || n > max[i]).Any() || sizes.Icon + 8 > sizes.Height || sizes.Button < sizes.Icon || sizes.SmallButton < sizes.SmallIcon)) throw new InvalidDataException("Некорректные размеры Windhawk.");
        if (backup["sizes"] is null && !restore)
        {
            using var key = Registry.LocalMachine.OpenSubKey(Mod + @"\Settings"); var values = new JsonObject();
            foreach (var name in SizeKeys) values[name] = key?.GetValue(name) is int v ? JsonValue.Create(unchecked((uint)v)) : null;
            backup["sizes"] = values; Persist();
        }
        var patch = restore ? backup["sizes"]?.AsObject() ?? throw new IOException("Нет сохранённых размеров.") : new JsonObject(SizeKeys.Select((name, i) => KeyValuePair.Create<string, JsonNode?>(name, JsonValue.Create(input[i]))));
        ValidateLegacyBackup(patch);
        var script = new StringBuilder("$ErrorActionPreference='Stop'\n$p='Registry::HKEY_LOCAL_MACHINE\\" + Mod + "\\Settings'\n$entry=Get-Item -LiteralPath $p\n$old=@{}\n");
        foreach (var name in SizeKeys) script.AppendLine($"$old['{name}']=$entry.GetValue('{name}',$null)");
        script.AppendLine("try {");
        foreach (var item in patch)
            script.AppendLine(item.Value is null ? $"Remove-ItemProperty -LiteralPath $p -Name '{item.Key}' -ErrorAction SilentlyContinue" : $"New-ItemProperty -LiteralPath $p -Name '{item.Key}' -Value ([uint32]{item.Value.Deserialize<long>()}) -PropertyType DWord -Force | Out-Null");
        script.AppendLine("$m=Split-Path $p\n$t=[int]([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() -band 2147483647)\n$v=(Get-Item -LiteralPath $m).GetValue('SettingsChangeTime',0)\nif($t -le $v){$t=($v+1) -band 2147483647}\nNew-ItemProperty -LiteralPath $m -Name SettingsChangeTime -Value $t -PropertyType DWord -Force | Out-Null\nexit 0\n} catch { foreach($n in $old.Keys){if($null -eq $old[$n]){Remove-ItemProperty -LiteralPath $p -Name $n -ErrorAction SilentlyContinue}else{New-ItemProperty -LiteralPath $p -Name $n -Value $old[$n] -PropertyType DWord -Force | Out-Null}}; exit 1 }");
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe")) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        info.Arguments = "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString()));
        using var process = Process.Start(info) ?? throw new IOException("Не удалось запустить настройку Windhawk.");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
        if (process.ExitCode != 0) throw new IOException("Windhawk не подтвердил изменение размеров.");
        using var readback = Registry.LocalMachine.OpenSubKey(Mod + @"\Settings");
        foreach (var item in patch)
        {
            var actual = readback?.GetValue(item.Key) is int n ? (long?)unchecked((uint)n) : null;
            if (actual != item.Value?.Deserialize<long>()) throw new IOException("Windhawk не сохранил размеры. Резервная копия сохранена.");
        }
        if (restore) { backup["sizes"] = null; Persist(); }
    }
}
