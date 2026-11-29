
public static class DesignSettings
{
    //false for light, true for dark
    public static bool DarkMode { get; set; } = false;
    public static int PassiveDriverPercent { get; set; }
    public static int AggressiveDriverPercent { get; set; }
    public static int NormalDriverPercent => 100 - PassiveDriverPercent - AggressiveDriverPercent;
}
