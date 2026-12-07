global using static BasaltDesk.UiLanguage;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;

namespace BasaltDesk;

// Keep both forms of a status message so switching languages does not repeat an
// update check or interrupt a model request or download.
internal readonly record struct Caption(string En, string Zh)
{
    public override string ToString() => IsChinese ? Zh : En;
    public static implicit operator string(Caption value) => value.ToString();
    public static implicit operator Caption(string text) => new(text, text);
    public static Caption operator +(Caption a, Caption b) => new(a.En + b.En, a.Zh + b.Zh);
    public static Caption operator +(string a, Caption b) => new(a + b.En, a + b.Zh);
    public static Caption operator +(Caption a, string b) => new(a.En + b, a.Zh + b);
}

internal static class UiLanguage
{
    private static readonly string Preference = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BasaltDesk", "language.txt");
    private static readonly Dictionary<string, Caption> Strings = ReadStrings();
    internal static bool IsChinese { get; private set; }

    private static Dictionary<string, Caption> ReadStrings()
    {
        using var stream = typeof(UiLanguage).Assembly.GetManifestResourceStream("BasaltDesk.Strings.json")
            ?? throw new InvalidDataException("The application language catalog is missing.");
        return JsonSerializer.Deserialize<Dictionary<string, Caption>>(stream)!;
    }

    internal static Caption T(string key, params object?[] args)
    {
        var text = Strings[key];
        if (args.Length == 0) return text;
        string Format(string format, bool chinese) => string.Format(CultureInfo.InvariantCulture, format,
            args.Select(arg => arg is Caption c ? (chinese ? c.Zh : c.En) : arg).ToArray());
        return new(Format(text.En, false), Format(text.Zh, true));
    }

    internal static void Initialize()
    {
        try { IsChinese = File.Exists(Preference) && File.ReadAllText(Preference).Trim() == "zh-CN"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { IsChinese = false; }
        ApplyResources();
    }

    internal static void Switch()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Preference)!);
        string temp = Preference + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, IsChinese ? "en" : "zh-CN");
            File.Move(temp, Preference, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        IsChinese = !IsChinese;
        ApplyResources();
    }

    private static void ApplyResources()
    {
        var resources = Application.Current.Resources;
        foreach (var (key, text) in Strings) resources["Ui." + key] = text.ToString();
    }
}
