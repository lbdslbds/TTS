using Microsoft.UI.Xaml;

namespace TTS;

internal static class AppSettings
{
    internal static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "lbdslbds", "TTS");
    private static readonly string ThemePath = Path.Combine(Folder, "theme.txt");

    internal static ElementTheme LoadTheme()
    {
        try
        {
            return File.ReadAllText(ThemePath).Trim() switch
            {
                nameof(ElementTheme.Dark) => ElementTheme.Dark,
                nameof(ElementTheme.Light) => ElementTheme.Light,
                _ => ElementTheme.Default
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ElementTheme.Default;
        }
    }

    internal static bool TrySaveTheme(ElementTheme theme)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(ThemePath, theme.ToString());
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
