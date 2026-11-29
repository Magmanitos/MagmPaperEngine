using Microsoft.Win32;

namespace MagmPaper.Windows;

internal sealed record WindowsThemeState(bool AppsLight, bool SystemLight, bool Transparency, bool WindowAccent,
    bool ShellAccent, string Accent);

internal sealed class WindowsThemeSettings(RegistryKey? workspace = null, string? directory = null)
{
    private const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string Dwm = @"Software\Microsoft\Windows\DWM";
    private const string ExplorerAccent = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent";
    private const string Desktop = @"Control Panel\Desktop";
    private readonly string? journal = directory is null ? null : Path.Combine(directory, "windows-colors-session.json");
    private readonly RegistryKey profile = workspace ?? Registry.CurrentUser;

    internal enum Option { AppsLight, SystemLight, Transparency, WindowAccent, ShellAccent }

    internal WindowsThemeState Read()
    {
        using var personalize = profile.OpenSubKey(Personalize);
        using var dwm = profile.OpenSubKey(Dwm);
        using var accent = profile.OpenSubKey(ExplorerAccent);
        var palette = accent?.GetValue("AccentPalette") as byte[];
        string color = palette is { Length: >= 16 }
            ? "#" + Convert.ToHexString(palette.AsSpan(12, 3))
            : dwm?.GetValue("ColorizationColor") is int value ? $"#{value & 0xffffff:X6}" : "#0078D4";
        return new(Flag(personalize, "AppsUseLightTheme", true), Flag(personalize, "SystemUsesLightTheme", true),
            Flag(personalize, "EnableTransparency", true), Flag(dwm, "ColorPrevalence", false),
            Flag(personalize, "ColorPrevalence", false), color);
    }

    internal void Set(Option option, bool value)
    {
        if (Apply([OptionChange(option, value)]) && workspace is null) Notify();
    }

    internal void SetOptions(IReadOnlyDictionary<Option, bool> options)
    {
        if (Apply(options.Select(option => OptionChange(option.Key, option.Value)).ToArray()) && workspace is null) Notify();
    }

    private static Change OptionChange(Option option, bool value)
    {
        int enabled = value ? 1 : 0;
        return option switch
        {
            Option.AppsLight => new Change(Personalize, "AppsUseLightTheme", enabled),
            Option.SystemLight => new Change(Personalize, "SystemUsesLightTheme", enabled),
            Option.Transparency => new Change(Personalize, "EnableTransparency", enabled),
            Option.WindowAccent => new Change(Dwm, "ColorPrevalence", enabled),
            Option.ShellAccent => new Change(Personalize, "ColorPrevalence", enabled),
            _ => throw new ArgumentOutOfRangeException(nameof(option))
        };
    }

    internal void SetAccent(string hex)
    {
        if (hex is not { Length: 7 } || hex[0] != '#' || !hex.Skip(1).All(char.IsAsciiHexDigit))
            throw new ArgumentException("Выберите цвет в формате #RRGGBB.", nameof(hex));

        var rgb = Convert.FromHexString(hex[1..]);
        using var key = profile.OpenSubKey(ExplorerAccent);
        var oldPalette = key?.GetValue("AccentPalette") as byte[];
        var palette = BuildPalette(rgb, oldPalette);
        int argb = unchecked((int)0xff000000) | rgb[0] << 16 | rgb[1] << 8 | rgb[2];
        int abgr = Pack(palette.AsSpan(12, 3));
        bool changed = Apply([new(Desktop, "AutoColorization", 0),
            new(ExplorerAccent, "AccentPalette", palette),
            new(ExplorerAccent, "AccentColorMenu", abgr),
            new(ExplorerAccent, "StartColorMenu", Pack(palette.AsSpan(16, 3))),
            new(Dwm, "AccentColor", abgr), new(Dwm, "ColorizationColor", argb)]);
        if (!changed || workspace is not null) return;
        Notify();
        NotifyColor(unchecked((uint)argb));
    }

    private static int Pack(ReadOnlySpan<byte> rgb) => unchecked((int)0xff000000) | rgb[2] << 16 | rgb[1] << 8 | rgb[0];

    private static byte[] BuildPalette(byte[] rgb, byte[]? previous)
    {
        // Explorer stores AccentLight3 … AccentDark3 as RGB plus one reserved byte.
        double[] shades = [.66, .46, .24, 0, -.2, -.4, -.58];
        byte[] palette = previous is { Length: >= 32 } ? (byte[])previous.Clone() : new byte[32];
        for (int index = 0; index < shades.Length; index++)
        {
            double shade = shades[index];
            for (int channel = 0; channel < rgb.Length; channel++)
            {
                int edge = shade >= 0 ? 255 : 0;
                palette[index * 4 + channel] = (byte)Math.Round(rgb[channel] + (edge - rgb[channel]) * Math.Abs(shade));
            }
        }
        return palette;
    }

    private static bool Flag(RegistryKey? key, string name, bool fallback) =>
        key?.GetValue(name) is int number ? number != 0 : fallback;

    private sealed record Change(string Path, string Name, object Value);
    private sealed record Value(int? Number, byte[]? Bytes)
    {
        internal static Value? Of(object? value) => value switch
        {
            null => null, int number => new(number, null), byte[] bytes => new(null, bytes),
            _ => throw new InvalidDataException("Формат системного цвета Windows неизвестен.")
        };

        internal bool IsValid => (Number is null) != (Bytes is null) && (Bytes is null || Bytes.Length <= 4096);
        internal bool Matches(object? value) => Bytes is { } bytes
            ? value is byte[] other && bytes.AsSpan().SequenceEqual(other) : value is int number && number == Number;

        internal void Write(RegistryKey key, string name)
        {
            if (Bytes is { } bytes) key.SetValue(name, bytes, RegistryValueKind.Binary);
            else key.SetValue(name, Number!.Value, RegistryValueKind.DWord);
        }
    }

    private sealed record Entry(string Path, string Name, Value? Before, Value Applied, Value? PreviousApplied = null);

    private bool Apply(Change[] changes, bool remember = true)
    {
        var modified = new List<Entry>(changes.Length);
        foreach (var change in changes)
        {
            using var key = profile.OpenSubKey(change.Path);
            var old = key?.GetValue(change.Name);
            var next = Value.Of(change.Value)!;
            if (!next.Matches(old)) modified.Add(new(change.Path, change.Name, Value.Of(old), next));
        }
        if (modified.Count == 0) return false;

        List<Entry>? oldJournal = remember && journal is not null ? ReadJournal() : null;
        if (oldJournal is not null)
        {
            var merged = oldJournal.ToList();
            foreach (var change in modified)
            {
                var index = merged.FindIndex(entry => entry.Path == change.Path && entry.Name == change.Name);
                if (index < 0) { merged.Add(change); continue; }
                var previous = merged[index];
                object? current = change.Before?.Number is { } number ? number : change.Before?.Bytes;
                merged[index] = previous.Applied.Matches(current) || previous.PreviousApplied?.Matches(current) == true
                    ? change with { Before = previous.Before, PreviousApplied = change.Before } : change;
            }
            WriteJournal(merged);
        }

        try
        {
            foreach (var change in modified)
            {
                using var key = profile.CreateSubKey(change.Path);
                change.Applied.Write(key, change.Name);
                if (!change.Applied.Matches(key.GetValue(change.Name)))
                    throw new IOException("Windows не подтвердила изменение темы.");
            }
        }
        catch
        {
            try
            {
                RestoreEntries(modified);
                if (oldJournal is not null) WriteJournal(oldJournal);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            throw;
        }
        return true;
    }

    internal bool HasChanges => journal is not null && File.Exists(journal);

    internal void Restore()
    {
        if (!HasChanges) return;
        RestoreEntries(ReadJournal());
        if (workspace is null)
        {
            Notify();
            NotifyColor(Convert.ToUInt32(Read().Accent[1..], 16) | 0xff000000);
        }
        WriteJournal([]);
    }

    internal void ResetShellAccent()
    {
        Apply([new(Personalize, "ColorPrevalence", 0)], remember: false);
        if (HasChanges)
        {
            var entries = ReadJournal();
            entries.RemoveAll(entry => entry.Path == Personalize && entry.Name == "ColorPrevalence");
            WriteJournal(entries);
        }
        if (workspace is null) Notify();
    }

    private void RestoreEntries(List<Entry> entries)
    {
        for (int index = entries.Count - 1; index >= 0; index--)
        {
            var entry = entries[index];
            using var key = profile.OpenSubKey(entry.Path, writable: true);
            var value = key?.GetValue(entry.Name);
            if (key is null || !(entry.Applied.Matches(value) || entry.PreviousApplied?.Matches(value) == true)) continue;
            if (entry.Before is null) key.DeleteValue(entry.Name, false);
            else entry.Before.Write(key, entry.Name);
        }
    }

    private List<Entry> ReadJournal()
    {
        if (!HasChanges) return [];
        var entries = DataFiles.Read<List<Entry>>(journal!);
        if (entries.Count > 11 || entries.Select(entry => (entry?.Path, entry?.Name)).Distinct().Count() != entries.Count ||
            entries.Any(entry => entry is null || !Allowed(entry.Path, entry.Name) || entry.Applied?.IsValid != true ||
                entry.Before?.IsValid == false || entry.PreviousApplied?.IsValid == false))
            throw new InvalidDataException("Резервная копия цветов Windows повреждена. Исходный файл сохранён.");
        return entries;
    }

    private static bool Allowed(string path, string name) => path switch
    {
        Personalize => name is "AppsUseLightTheme" or "SystemUsesLightTheme" or "EnableTransparency" or "ColorPrevalence",
        Dwm => name is "ColorPrevalence" or "AccentColor" or "ColorizationColor",
        ExplorerAccent => name is "AccentPalette" or "AccentColorMenu" or "StartColorMenu",
        Desktop => name == "AutoColorization",
        _ => false
    };

    private void WriteJournal(List<Entry> entries)
    {
        if (entries.Count == 0) File.Delete(journal!);
        else DataFiles.Write(journal!, entries);
    }

    private static void NotifyColor(uint color) =>
        _ = Win32.SendMessageTimeout(0xffff, 0x0320, color, 0, 2, 200, out _);

    private static void Notify() =>
        _ = Win32.Broadcast(0xffff, 0x001a, 0, "ImmersiveColorSet", 2, 200, out _);
}
