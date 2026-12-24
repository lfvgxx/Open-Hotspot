using System.Windows;
using System.Windows.Threading;
using OpenHotspot.Core;

namespace OpenHotspot.App;

/// <summary>
/// Arranque de la app (fase 2, bloque 2): carga las preferencias de UI,
/// aplica el tema antes de mostrar la ventana e interpreta los argumentos.
///
/// Argumentos:
///   --direct   Fuerza el modo directo (motor en este proceso). Solo se
///              honra si la app ya corre elevada; es el argumento con el
///              que la propia app se relanza como administrador cuando no
///              hay servicio. Sin elevación se ignora y manda la detección
///              normal (servicio si responde; si no, aviso con opciones).
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        bool forceDirect = e.Args.Any(arg =>
            string.Equals(arg, "--direct", StringComparison.OrdinalIgnoreCase));

        AppPreferences preferences = AppPreferences.Load();
        ThemeManager.Apply(preferences.Theme);

        var window = new MainWindow(preferences, forceDirect);
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherUnhandledException(
        object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Última red: un fallo inesperado de UI se muestra en español y se
        // registra, en vez de cerrar la app sin explicación.
        try
        {
            var logger = new HotspotLogger();
            logger.Error("Error inesperado en la interfaz.", e.Exception);
            MessageBox.Show(
                "Ha ocurrido un error inesperado en la interfaz:\n\n" +
                $"{e.Exception.Message}\n\n" +
                $"El detalle quedó en el registro:\n{logger.LogFilePath}",
                "Open Hotspot", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
            // Si ni el aviso funciona, no hay más que hacer aquí.
        }
        e.Handled = true;
    }
}
