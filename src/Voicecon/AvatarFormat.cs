namespace Voicecon;

public static partial class Avatars
{
    public const int MaxSharedBytes = 48 * 1024;
    public static bool ValidId(string? id) => id is { Length: 32 } && id.All(Uri.IsHexDigit);
    public static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    public static Color? ParseColor(string? hex)
    {
        if (hex is not { Length: 7 } || hex[0] != '#' || !hex.Skip(1).All(Uri.IsHexDigit)) return null;
        return Color.FromArgb(Convert.ToInt32(hex[1..3], 16), Convert.ToInt32(hex[3..5], 16), Convert.ToInt32(hex[5..7], 16));
    }
}
