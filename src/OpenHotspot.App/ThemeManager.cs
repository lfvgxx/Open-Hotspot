// Tema claro/oscuro/sistema de la app (fase 2, bloque 2), sin NuGet.
//
// Cómo funciona: todos los colores de la interfaz son pinceles con clave en
// Application.Resources y la XAML los referencia con DynamicResource.
// Aplicar un tema = sustituir esos pinceles por los de la paleta elegida;
// WPF repinta solo. El tema «Sistema» lee AppsUseLightTheme del registro
// (HKCU\...\Themes\Personalize), que es el ajuste «modo de aplicación» de
// Windows, y la ventana lo reaplica si Windows cambia de tema.
//
// El QR es la excepción deliberada: siempre módulos negros sobre blanco,
// sea cual sea el tema, para que la cámara lo lea sin sorpresas.
//
// Limitación conocida: las barras de desplazamiento y algunos desplegables
// nativos de WPF conservan parte del aspecto del sistema en tema oscuro;
// el contenido de la ventana sí sigue la paleta completa.

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace OpenHotspot.App;

internal static class ThemeManager
{
    private static readonly IReadOnlyDictionary<string, Color> LightPalette =
        new Dictionary<string, Color>
        {
            ["WindowBrush"] = Hex("#F7FAFA"),
            ["SurfaceBrush"] = Hex("#FFFFFF"),
            ["SurfaceMutedBrush"] = Hex("#EDF3F3"),
            ["InputBrush"] = Hex("#FFFFFF"),
            ["TextBrush"] = Hex("#22383D"),
            ["MutedBrush"] = Hex("#5A6B70"),
            ["BorderBrush"] = Hex("#C9D4D6"),
            ["HeaderBrush"] = Hex("#12333A"),
            ["HeaderMutedBrush"] = Hex("#B9D2D2"),
            ["AccentBrush"] = Hex("#0E6E6E"),
            ["AccentHoverBrush"] = Hex("#0A4F4F"),
            ["AccentDisabledBrush"] = Hex("#9DB8B8"),
            ["OnAccentBrush"] = Hex("#FFFFFF"),
            ["SecondaryButtonBrush"] = Hex("#EDF3F3"),
            ["NoticeBrush"] = Hex("#FFF6E0"),
            ["NoticeBorderBrush"] = Hex("#E3C878"),
            ["NoticeTextBrush"] = Hex("#4A3D10"),
            ["ErrorSurfaceBrush"] = Hex("#FDECEA"),
            ["ErrorBorderBrush"] = Hex("#E0A49E"),
            ["ErrorTextBrush"] = Hex("#6E1F16"),
            ["BannerBrush"] = Hex("#EAF2F2"),
            ["BannerBorderBrush"] = Hex("#9FC4C4"),
            ["BannerTextBrush"] = Hex("#17383D"),
            ["SeverityOkBrush"] = Hex("#2E7D4F"),
            ["SeverityInfoBrush"] = Hex("#3E6E8E"),
            ["SeverityWarnBrush"] = Hex("#B07D10"),
            ["SeverityErrorBrush"] = Hex("#B3261E"),
            ["StateOffBrush"] = Hex("#8A9A9D"),
            ["StateBusyBrush"] = Hex("#D97A06"),
            ["StateOkBrush"] = Hex("#2E8B57"),
            ["StateErrorBrush"] = Hex("#B3261E"),
        };

    private static readonly IReadOnlyDictionary<string, Color> DarkPalette =
        new Dictionary<string, Color>
        {
            ["WindowBrush"] = Hex("#10181B"),
            ["SurfaceBrush"] = Hex("#1A2429"),
            ["SurfaceMutedBrush"] = Hex("#22333A"),
            ["InputBrush"] = Hex("#141E23"),
            ["TextBrush"] = Hex("#E6EDEF"),
            ["MutedBrush"] = Hex("#9DB2B8"),
            ["BorderBrush"] = Hex("#33454C"),
            ["HeaderBrush"] = Hex("#0B2229"),
            ["HeaderMutedBrush"] = Hex("#8FB3B3"),
            ["AccentBrush"] = Hex("#128080"),
            ["AccentHoverBrush"] = Hex("#0E6E6E"),
            ["AccentDisabledBrush"] = Hex("#3D5A5A"),
            ["OnAccentBrush"] = Hex("#FFFFFF"),
            ["SecondaryButtonBrush"] = Hex("#22333A"),
            ["NoticeBrush"] = Hex("#3A2F12"),
            ["NoticeBorderBrush"] = Hex("#8A6D1F"),
            ["NoticeTextBrush"] = Hex("#F2D98C"),
            ["ErrorSurfaceBrush"] = Hex("#3D1D1A"),
            ["ErrorBorderBrush"] = Hex("#8A4A42"),
            ["ErrorTextBrush"] = Hex("#F5C6C0"),
            ["BannerBrush"] = Hex("#16303A"),
            ["BannerBorderBrush"] = Hex("#2E5A66"),
            ["BannerTextBrush"] = Hex("#D7E8EA"),
            ["SeverityOkBrush"] = Hex("#5FBF8A"),
            ["SeverityInfoBrush"] = Hex("#7FB3D5"),
            ["SeverityWarnBrush"] = Hex("#E3B341"),
            ["SeverityErrorBrush"] = Hex("#F08A80"),
            ["StateOffBrush"] = Hex("#7A8B8F"),
            ["StateBusyBrush"] = Hex("#E8A33D"),
            ["StateOkBrush"] = Hex("#5FBF8A"),
            ["StateErrorBrush"] = Hex("#F08A80"),
        };

    /// <summary>True si el tema efectivo (resolviendo «Sistema») es oscuro.</summary>
    public static bool ResolveDark(AppTheme theme) => theme switch
    {
        AppTheme.Oscuro => true,
        AppTheme.Claro => false,
        _ => IsWindowsAppThemeDark(),
    };

    /// <summary>
    /// Aplica la paleta a Application.Resources y, si se pasa la ventana,
    /// ajusta también su barra de título (modo oscuro inmersivo de DWM).
    /// </summary>
    public static void Apply(AppTheme theme, Window? window = null)
    {
        bool dark = ResolveDark(theme);
        var palette = dark ? DarkPalette : LightPalette;
        ResourceDictionary resources = Application.Current.Resources;
        foreach ((string key, Color color) in palette)
            resources[key] = new SolidColorBrush(color);

        if (window is not null)
            ApplyTitleBar(window, dark);
    }

    /// <summary>Pincel actual de una clave (para elementos creados en código).</summary>
    public static Brush Brush(string key) =>
        Application.Current.Resources[key] as Brush ?? Brushes.Gray;

    private static bool IsWindowsAppThemeDark()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            // AppsUseLightTheme: 1 = claro, 0 = oscuro. Si falta, claro.
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyTitleBar(Window window, bool dark)
    {
        try
        {
            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
                return;
            int useDark = dark ? 1 : 0;
            // DWMWA_USE_IMMERSIVE_DARK_MODE: 20 en Windows 10 1903+,
            // 19 en builds anteriores. Se intenta el nuevo y luego el viejo.
            if (DwmSetWindowAttribute(handle, 20, ref useDark, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, 19, ref useDark, sizeof(int));
        }
        catch (Exception ex) when (ex is DllNotFoundException
                                       or EntryPointNotFoundException)
        {
            // Sin DWM no pasa nada: solo la barra de título queda clara.
        }
    }

    private static Color Hex(string hex) =>
        (Color)ColorConverter.ConvertFromString(hex);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr windowHandle, int attribute, ref int value, int valueSize);
}
