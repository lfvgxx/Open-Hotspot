using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using OpenHotspot.Core;

namespace OpenHotspot.App;

/// <summary>
/// Ventana principal de Open Hotspot (fase 2, bloque 2).
///
/// Modos de operación (ver HotspotBackend.cs):
/// - Servicio: la app corre sin administrador y controla el servicio
///   Windows por IPC. Cerrar la ventana NO apaga el hotspot.
/// - Directo: motor en este proceso elevado, como la fase 1. Cerrar la
///   ventana detiene el hotspot limpiamente.
/// - Sin servicio: si el servicio no responde y la app no está elevada, se
///   muestra un aviso con las dos salidas (instalar el servicio o relanzar
///   la app elevada en modo directo). Si ya está elevada y el servicio no
///   está instalado o está detenido, se entra en modo directo sin relanzar.
///
/// Code-behind directo contra IHotspotBackend, sin frameworks MVVM: una
/// ventana, estado pequeño. El estado y los clientes se sondean cada 3 s
/// en ambos modos (en servicio no hay eventos por IPC; en directo el
/// sondeo es local y barato, y unifica el comportamiento).
/// </summary>
public partial class MainWindow : Window
{
    private readonly AppPreferences _preferences;
    private readonly bool _forceDirect;
    private readonly HotspotLogger _logger = new();
    private readonly DispatcherTimer _pollTimer;

    private IHotspotBackend? _backend;
    private HotspotSettings _settings = new();
    private HotspotStatusSnapshot? _snapshot;
    private HotspotState _state = HotspotState.Detenido;
    private bool _isElevated;
    private int _connectedCount;

    private bool _initializing = true;   // suprimiendo eventos al construir
    private bool _loadingUi;             // volcando ajustes en la UI
    private bool _populatingConnections;
    private bool _busy;                  // arranque/parada en curso desde la UI
    private bool _polling;
    private bool _diagnosing;
    private bool _diagnosticsQueued;
    private bool _autoStartAttempted;
    private bool _closing;
    private bool _allowClose;
    private bool _messageIsError;
    private readonly HashSet<string> _renamesInFlight =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _reservationsByMac =
        new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<ClientRow> Clients { get; } = [];
    public ObservableCollection<DiagnosticRow> Diagnostics { get; } = [];

    internal MainWindow(AppPreferences preferences, bool forceDirect)
    {
        _preferences = preferences;
        _forceDirect = forceDirect;

        InitializeComponent();
        DataContext = this;

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) }; // clientes en tiempo real
        _pollTimer.Tick += async (_, _) => await PollAsync();

        LogPathText.Text = $"Registro de actividad: {_logger.LogFilePath}";

        // Preferencias de UI (tema, QR, historial) sin disparar guardados.
        ThemeCombo.SelectedIndex = _preferences.Theme switch
        {
            AppTheme.Claro => 1,
            AppTheme.Oscuro => 2,
            _ => 0,
        };
        ShowHistoryCheck.IsChecked = _preferences.ShowClientHistory;
        ApplyQrVisibility();
        UpdateControls();
        _initializing = false;

        // Si Windows cambia de tema y estamos en «Sistema», seguirlo.
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        Activated += OnWindowActivated;

        Loaded += async (_, _) =>
            await InitializeAsync(allowAutoStart: true, autoDirectIfElevated: true);
    }

    // ------------------------------------------------------------------
    // Detección de modo al abrir / reintentar
    // ------------------------------------------------------------------

    private async Task InitializeAsync(bool allowAutoStart, bool autoDirectIfElevated)
    {
        _isElevated = Elevation.IsElevated();

        if (_forceDirect && _isElevated)
        {
            await EnterDirectModeAsync(notice: null);
        }
        else
        {
            ModeBadgeText.Text = "Detectando el servicio…";
            ServiceProbe probe = await ServiceDetection.ProbeAsync();
            if (probe.IsAvailable)
            {
                await EnterServiceModeAsync(probe);
            }
            else if (_isElevated && autoDirectIfElevated
                     && probe.Error!.Code is "ServiceNotInstalled" or "ServiceNotRunning")
            {
                await EnterDirectModeAsync(
                    $"{probe.Error.Message} Como la aplicación ya corre como " +
                    "administrador, se usa el modo directo.");
            }
            else
            {
                EnterNoServiceState(probe.Error!);
            }
        }

        _pollTimer.Start();

        // Autoarranque al abrir la app (casilla AutoStartHotspot), una vez.
        if (allowAutoStart && !_autoStartAttempted && _backend is not null
            && _settings.AutoStartHotspot && _state == HotspotState.Detenido)
        {
            _autoStartAttempted = true;
            await StartHotspotAsync();
        }
    }

    private async Task EnterServiceModeAsync(ServiceProbe probe)
    {
        var backend = new ServiceBackend(probe.Client!);
        string badge = "Modo servicio · sin administrador";
        if (!string.IsNullOrWhiteSpace(probe.Ping?.ServiceVersion))
            badge += $" · servicio v{probe.Ping.ServiceVersion}";
        await EnterBackendAsync(backend, badge);
    }

    private async Task EnterDirectModeAsync(string? notice)
    {
        var backend = new DirectBackend(_logger);
        await EnterBackendAsync(backend, backend.ModeLabel);
        if (notice is not null && _backend is not null)
            ShowMessage(notice, isError: false);
    }

    private async Task EnterBackendAsync(IHotspotBackend backend, string badge)
    {
        _backend?.Dispose();
        _backend = backend;
        _backend.WarningRaised += Backend_WarningRaised;

        BannerBorder.Visibility = Visibility.Collapsed;
        ModeBadgeText.Text = badge;
        CloseBehaviorText.Text = backend.ClosingAppStopsHotspot
            ? "En modo directo, cerrar esta ventana detiene el hotspot."
            : "Cerrar esta ventana no apaga el hotspot: seguirá en marcha " +
              "en el servicio. Deténlo con el botón de arriba u «ohctl stop».";
        ClearMessage();

        try
        {
            _settings = await backend.LoadSettingsAsync();
        }
        catch (HotspotException ex) when (IsServiceError(ex))
        {
            EnterNoServiceState(ex);
            return;
        }
        catch (Exception ex)
        {
            _settings = new HotspotSettings();
            ShowMessage($"No se pudieron cargar los ajustes guardados: {ex.Message}",
                        isError: true);
            _logger.Warn($"Error cargando ajustes: {ex.Message}");
        }

        PopulateSettingsUi(_settings);
        await RefreshConnectionsAsync();
        await RefreshStatusAndClientsAsync();
        QueueDiagnostics();
        UpdateControls();
    }

    /// <summary>
    /// Sin servicio utilizable y sin elevación: aviso con las dos salidas
    /// (instalar/iniciar el servicio, o modo directo elevado). El
    /// diagnóstico sigue disponible en local para ayudar a resolverlo.
    /// </summary>
    private void EnterNoServiceState(HotspotException error)
    {
        if (_backend is not null)
        {
            _backend.WarningRaised -= Backend_WarningRaised;
            _backend.Dispose();
            _backend = null;
        }

        ModeBadgeText.Text = "Sin servicio · control no disponible";
        CloseBehaviorText.Text = "";
        StateText.Text = "Sin conexión con el servicio";
        StateDot.Fill = ThemeManager.Brush("StateErrorBrush");
        StateDetailText.Text =
            "Instala o inicia el servicio, o usa el modo directo como administrador.";

        BannerTitle.Text = error.Code switch
        {
            "ServiceNotInstalled" => "El servicio Open Hotspot no está instalado",
            "ServiceNotRunning" => "El servicio Open Hotspot está detenido",
            "ServiceNotResponding" => "El servicio Open Hotspot no responde",
            "ServiceAccessDenied" => "Sin acceso al servicio Open Hotspot",
            "ServiceImpersonation" => "El canal de control lo atiende otro proceso",
            _ => "No se pudo contactar con el servicio Open Hotspot",
        };
        BannerText.Text =
            error.Message + Environment.NewLine + Environment.NewLine +
            "Tienes dos caminos: instalar el servicio una sola vez (la app " +
            "dejará de pedir administrador y el hotspot seguirá en marcha " +
            "aunque la cierres), o usar el modo directo de la fase 1 " +
            "ejecutando la aplicación como administrador.";
        BannerInstallText.Text = BuildServiceHelpText(error.Code);
        DirectModeButton.Content = _isElevated
            ? "Usar modo directo"
            : "Usar modo directo (administrador)";
        BannerBorder.Visibility = Visibility.Visible;

        _logger.Warn($"Sin servicio: [{error.Code}] {error.Message}");
        UpdateControls();
        QueueDiagnostics();
    }

    /// <summary>
    /// Texto de ayuda exacto que la app promete para instalar/iniciar el
    /// servicio. La guía completa irá en docs/FASE2.md (bloque 3); aquí va
    /// el flujo manual con sc.exe y la ruta real del ejecutable del
    /// servicio si se encuentra junto a la app o en la carpeta de build.
    /// </summary>
    private static string BuildServiceHelpText(string errorCode)
    {
        if (errorCode == "ServiceNotRunning")
        {
            return
                "Para iniciar el servicio:" + Environment.NewLine +
                "1. Abre services.msc y arranca el servicio «Open Hotspot», o" +
                Environment.NewLine +
                "2. En PowerShell como administrador ejecuta:" + Environment.NewLine +
                "     sc.exe start OpenHotspot" + Environment.NewLine +
                "3. Pulsa «Volver a comprobar» en esta ventana." + Environment.NewLine +
                Environment.NewLine +
                "Si quieres que el hotspot arranque solo con Windows, marca " +
                "en la app «Iniciar el hotspot automáticamente al iniciar el " +
                "servicio» y deja el servicio en arranque automático.";
        }

        string serviceExe = FindServiceExePath()
            ?? @"<carpeta del proyecto>\src\OpenHotspot.Service\bin\Release\" +
               @"net10.0-windows10.0.19041.0\OpenHotspot.Service.exe";
        return
            "Para instalar el servicio (una sola vez; guía completa en " +
            "docs\\FASE2.md):" + Environment.NewLine +
            "1. Compila el proyecto con build.ps1." + Environment.NewLine +
            "2. Abre PowerShell como administrador y ejecuta:" + Environment.NewLine +
            $"     sc.exe create OpenHotspot binPath= \"{serviceExe}\" " +
            "start= auto DisplayName= \"Open Hotspot\"" + Environment.NewLine +
            "     sc.exe description OpenHotspot \"Punto de acceso Wi-Fi de Open Hotspot.\"" +
            Environment.NewLine +
            "     sc.exe start OpenHotspot" + Environment.NewLine +
            "3. Pulsa «Volver a comprobar» en esta ventana." + Environment.NewLine +
            Environment.NewLine +
            "Para desinstalarlo: sc.exe stop OpenHotspot y después " +
            "sc.exe delete OpenHotspot (también como administrador).";
    }

    private static string? FindServiceExePath()
    {
        string baseDirectory = AppContext.BaseDirectory;
        string[] candidates =
        [
            // Instalación futura: servicio junto a la app.
            Path.Combine(baseDirectory, "OpenHotspot.Service.exe"),
            // Árbol de build del repo: src\OpenHotspot.App\bin\<cfg>\<tfm>\
            // -> src\OpenHotspot.Service\bin\<cfg>\<tfm>\
            Path.GetFullPath(Path.Combine(
                baseDirectory, "..", "..", "..", "..",
                "OpenHotspot.Service", "bin", "Release",
                "net10.0-windows10.0.19041.0", "OpenHotspot.Service.exe")),
            Path.GetFullPath(Path.Combine(
                baseDirectory, "..", "..", "..", "..",
                "OpenHotspot.Service", "bin", "Debug",
                "net10.0-windows10.0.19041.0", "OpenHotspot.Service.exe")),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private async void RetryServiceButton_Click(object sender, RoutedEventArgs e)
    {
        RetryServiceButton.IsEnabled = false;
        DirectModeButton.IsEnabled = false;
        try
        {
            // Al reintentar a mano no se salta al modo directo aunque la app
            // esté elevada: el usuario está intentando usar el servicio.
            await InitializeAsync(allowAutoStart: false, autoDirectIfElevated: false);
        }
        finally
        {
            RetryServiceButton.IsEnabled = true;
            DirectModeButton.IsEnabled = true;
        }
    }

    private async void DirectModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isElevated)
        {
            await EnterDirectModeAsync(notice: null);
            return;
        }

        string? error = Elevation.RelaunchElevated("--direct");
        if (error is not null)
        {
            ShowMessage(error, isError: true);
            return;
        }
        // La instancia elevada ya está en marcha: esta se cierra sin tocar
        // nada (no hay backend ni hotspot que detener).
        _allowClose = true;
        Close();
    }

    private static bool IsServiceError(HotspotException ex) =>
        ex.Code.StartsWith("Service", StringComparison.Ordinal);

    // ------------------------------------------------------------------
    // Ajustes
    // ------------------------------------------------------------------

    private void PopulateSettingsUi(HotspotSettings settings)
    {
        _loadingUi = true;
        SsidBox.Text = settings.Ssid;
        SetPassword(settings.Password);
        AutoStartServiceCheck.IsChecked = settings.AutoStartOnServiceStart;
        AutoStartAppCheck.IsChecked = settings.AutoStartHotspot;
        NetworkModeCombo.SelectedIndex =
            settings.NetworkMode == NetworkMode.OwnNetwork ? 1 : 0;
        GatewayBox.Text = settings.OwnNetworkGatewayAddress;
        PoolStartBox.Text = settings.DhcpPoolStart ?? "";
        PoolEndBox.Text = settings.DhcpPoolEnd ?? "";
        LocalDomainBox.Text = settings.LocalDomain ?? "";
        DnsUpstreamAutoCheck.IsChecked = settings.DnsUpstreamAuto;
        DnsUpstreamBox.Text = string.Join(", ", settings.DnsUpstreamServers);
        DnsBlockingCheck.IsChecked = settings.DnsBlockingEnabled;
        BlockResponseCombo.SelectedIndex =
            settings.DnsBlockResponse == DnsBlockResponseMode.ZeroAddress ? 1 : 0;
        BlocklistPathBox.Text = settings.DnsBlocklistPath ?? "";
        _loadingUi = false;
        UpdateOwnNetworkPanelVisibility();
        UpdateReservations(settings.DhcpReservations);
        UpdateQr();
    }

    /// <summary>Ajustes completos desde la UI (para iniciar y para cerrar).</summary>
    private HotspotSettings CollectSettingsFromUi()
    {
        HotspotSettings settings = CloneSettings(_settings);
        settings.Ssid = SsidBox.Text.Trim();
        settings.Password = GetPassword();
        // Si la lista de conexiones no se pudo cargar, conservar la
        // upstream guardada en vez de borrarla por accidente.
        settings.UpstreamConnectionName = SelectedConnection?.Name
            ?? (UpstreamCombo.Items.Count == 0
                ? _settings.UpstreamConnectionName
                : null);
        settings.AutoStartOnServiceStart = AutoStartServiceCheck.IsChecked == true;
        settings.AutoStartHotspot = AutoStartAppCheck.IsChecked == true;
        settings.NetworkMode = SelectedNetworkMode;
        settings.OwnNetworkGatewayAddress = GatewayBox.Text.Trim();
        settings.DhcpPoolStart = NullIfBlank(PoolStartBox.Text);
        settings.DhcpPoolEnd = NullIfBlank(PoolEndBox.Text);
        settings.LocalDomain = NullIfBlank(LocalDomainBox.Text);
        settings.DnsUpstreamAuto = DnsUpstreamAutoCheck.IsChecked == true;
        settings.DnsUpstreamServers = DnsUpstreamBox.Text
            .Split(new[] { ',', ';', ' ', '\t' },
                   StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        settings.DnsBlockingEnabled = DnsBlockingCheck.IsChecked == true;
        settings.DnsBlockResponse =
            (BlockResponseCombo.SelectedItem as ComboBoxItem)?.Tag as string
            == "ZeroAddress"
                ? DnsBlockResponseMode.ZeroAddress
                : DnsBlockResponseMode.NxDomain;
        settings.DnsBlocklistPath = NullIfBlank(BlocklistPathBox.Text);
        // Las reservas se gestionan desde la fila del cliente; Collect
        // parte de CloneSettings(_settings), así que se conservan.
        HotspotValidation.NormalizeOwnNetwork(settings);
        return settings;
    }

    private NetworkMode SelectedNetworkMode =>
        (NetworkModeCombo.SelectedItem as ComboBoxItem)?.Tag as string
        == "OwnNetwork"
            ? NetworkMode.OwnNetwork
            : NetworkMode.Ics;

    private static string? NullIfBlank(string text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private void UpdateOwnNetworkPanelVisibility()
    {
        OwnNetworkPanel.Visibility = SelectedNetworkMode == NetworkMode.OwnNetwork
            ? Visibility.Visible
            : Visibility.Collapsed;
        DnsUpstreamBox.IsEnabled = DnsUpstreamAutoCheck.IsChecked != true;
    }

    private void NetworkModeCombo_SelectionChanged(
        object sender, SelectionChangedEventArgs e)
    {
        UpdateOwnNetworkPanelVisibility();
        if (!_loadingUi && !_initializing)
            QueueDiagnostics();
    }

    private void DnsUpstreamAutoCheck_Changed(object sender, RoutedEventArgs e) =>
        UpdateOwnNetworkPanelVisibility();

    private void BlocklistBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Lista de bloqueo DNS (formato hosts)",
            Filter = "Listas de bloqueo (*.txt)|*.txt|Todos los archivos (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true)
            BlocklistPathBox.Text = dialog.FileName;
    }

    private async void BlocklistReloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_backend is null)
            return;
        try
        {
            OwnNetworkDnsStatus status = await _backend.ReloadDnsBlocklistAsync();
            UpdateDnsStatsText(status);
            ShowMessage(
                status.Running
                    ? $"Lista de bloqueo recargada: {status.BlockedDomainCount} dominio(s)."
                    : "El DNS propio no está en marcha; la lista se cargará al " +
                      "arrancar en modo red propia.",
                isError: false);
        }
        catch (HotspotException ex) when (IsServiceError(ex))
        {
            EnterNoServiceState(ex);
        }
        catch (Exception ex)
        {
            ShowMessage($"No se pudo recargar la lista: {ex.Message}", isError: true);
        }
    }

    private void UpdateReservations(
        IReadOnlyList<DhcpReservationSetting> reservations)
    {
        _reservationsByMac.Clear();
        foreach (DhcpReservationSetting reservation in reservations)
            _reservationsByMac[reservation.MacAddress] = reservation.IpAddress;
        foreach (ClientRow row in Clients)
            row.SetReservation(_reservationsByMac.GetValueOrDefault(row.Mac));
    }

    private void UpdateDnsStatsText(OwnNetworkDnsStatus status)
    {
        if (status.Statistics is not { } stats)
        {
            DnsStatsText.Text =
                "DNS propio detenido. Las estadísticas aparecerán aquí al " +
                "arrancar en red propia.";
            return;
        }
        string upstreams = status.Upstreams.Count > 0
            ? string.Join(", ", status.Upstreams)
            : "—";
        DnsStatsText.Text =
            $"DNS propio {(status.Running ? "en marcha" : "detenido (última sesión)")}: " +
            $"{stats.Queries} consulta(s), {stats.Blocked} bloqueada(s), " +
            $"{stats.CacheHits} de caché, {stats.Forwarded} reenviada(s), " +
            $"{stats.ServFail} SERVFAIL · {status.BlockedDomainCount} dominio(s) " +
            $"en la lista · upstream {upstreams}.";
    }

    /// <summary>
    /// Solo los autoarranques, sobre los ajustes guardados: es lo único que
    /// se puede cambiar con el hotspot activo (saveSettings rechaza tocar
    /// SSID/clave/upstream en caliente con HotspotActive).
    /// </summary>
    private HotspotSettings CollectAutoStartSettings()
    {
        HotspotSettings settings = CloneSettings(_settings);
        settings.AutoStartOnServiceStart = AutoStartServiceCheck.IsChecked == true;
        settings.AutoStartHotspot = AutoStartAppCheck.IsChecked == true;
        return settings;
    }

    private static HotspotSettings CloneSettings(HotspotSettings settings) =>
        settings.Clone();

    private async void AutoStartCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi || _initializing || _backend is null)
            return;
        try
        {
            _settings = await _backend.SaveSettingsAsync(CollectAutoStartSettings());
        }
        catch (HotspotException ex) when (IsServiceError(ex))
        {
            EnterNoServiceState(ex);
        }
        catch (Exception ex)
        {
            ShowMessage($"No se pudieron guardar los ajustes de autoarranque: {ex.Message}",
                        isError: true);
            _logger.Warn($"Guardar autoarranque: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Conexiones
    // ------------------------------------------------------------------

    private ConnectionInfo? SelectedConnection =>
        (UpstreamCombo.SelectedItem as ConnectionItem)?.Info;

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) =>
        await RefreshConnectionsAsync();

    private async Task RefreshConnectionsAsync()
    {
        if (_backend is null)
            return;

        string? previouslySelected =
            SelectedConnection?.Name ?? _settings.UpstreamConnectionName;

        IReadOnlyList<ConnectionInfo> connections;
        try
        {
            connections = await _backend.ListConnectionsAsync();
        }
        catch (HotspotException ex) when (IsServiceError(ex))
        {
            EnterNoServiceState(ex);
            return;
        }
        catch (Exception ex)
        {
            _populatingConnections = true;
            UpstreamCombo.Items.Clear();
            _populatingConnections = false;
            ShowMessage($"No se pudieron listar las conexiones: {ex.Message}",
                        isError: true);
            _logger.Warn($"ListConnections: {ex.Message}");
            return;
        }

        var ordered = connections
            .OrderByDescending(c => c.IsUpstreamCandidate)
            .ThenByDescending(c => c.IsConnected)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new ConnectionItem(c))
            .ToList();

        _populatingConnections = true;
        UpstreamCombo.Items.Clear();
        foreach (ConnectionItem item in ordered)
            UpstreamCombo.Items.Add(item);
        UpstreamCombo.SelectedItem =
            ordered.FirstOrDefault(i => string.Equals(
                i.Info.Name, previouslySelected, StringComparison.OrdinalIgnoreCase))
            ?? ordered.FirstOrDefault(i => i.Info.IsUpstreamCandidate)
            ?? ordered.FirstOrDefault();
        _populatingConnections = false;
    }

    private void UpstreamCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_populatingConnections && !_initializing)
            QueueDiagnostics();
    }

    // ------------------------------------------------------------------
    // Clave y QR
    // ------------------------------------------------------------------

    private string GetPassword() =>
        ShowPasswordCheck.IsChecked == true ? PasswordTextBox.Text : PasswordBox.Password;

    private void SetPassword(string password)
    {
        PasswordBox.Password = password;
        PasswordTextBox.Text = password;
    }

    private void ShowPasswordCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (ShowPasswordCheck.IsChecked == true)
        {
            PasswordTextBox.Text = PasswordBox.Password;
            PasswordTextBox.Visibility = Visibility.Visible;
            PasswordBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            PasswordBox.Password = PasswordTextBox.Text;
            PasswordBox.Visibility = Visibility.Visible;
            PasswordTextBox.Visibility = Visibility.Collapsed;
        }
        UpdateQr();
    }

    private void GenerateButton_Click(object sender, RoutedEventArgs e)
    {
        SetPassword(PasswordGenerator.Generate());
        UpdateQr();
    }

    private void SsidBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateQr();

    private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e) => UpdateQr();

    private void PasswordTextBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateQr();

    private void QrToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _preferences.QrVisible = !_preferences.QrVisible;
        _preferences.Save();
        ApplyQrVisibility();
        UpdateQr();
    }

    private void ApplyQrVisibility()
    {
        bool show = _preferences.QrVisible && _backend is not null;
        QrPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        QrToggleButton.Content = _preferences.QrVisible ? "Ocultar" : "Mostrar";
        QrToggleButton.IsEnabled = _backend is not null;
    }

    /// <summary>
    /// Regenera el QR desde los campos SSID/clave (matriz del Core, pintada
    /// con zona tranquila de 4 módulos en QrCodeView). Si los datos aún no
    /// son válidos o el payload no cabe, se explica en vez de pintar un QR
    /// que no funcionaría.
    /// </summary>
    private void UpdateQr()
    {
        if (_backend is null)
            return;

        string ssid = SsidBox.Text.Trim();
        string password = GetPassword();

        string? error = HotspotValidation.ValidateSsid(ssid)
                        ?? HotspotValidation.ValidatePassword(password);
        if (error is not null)
        {
            QrView.Matrix = null;
            QrCaptionText.Text = "";
            QrErrorText.Text =
                $"El código QR aparecerá cuando el nombre y la clave sean válidos. {error}";
            QrErrorText.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            QrView.Matrix = WifiQrCode.Create(ssid, password);
            QrErrorText.Visibility = Visibility.Collapsed;
            QrCaptionText.Text =
                $"Apunta la cámara del móvil para unirse a «{ssid}» sin teclear la clave.";
            AutomationProperties.SetName(
                QrView, $"Código QR para unirse a la red {ssid}");
        }
        catch (HotspotException ex)
        {
            QrView.Matrix = null;
            QrCaptionText.Text = "";
            QrErrorText.Text = ex.Message;
            QrErrorText.Visibility = Visibility.Visible;
        }
    }

    // ------------------------------------------------------------------
    // Iniciar / detener
    // ------------------------------------------------------------------

    private async void ToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _backend is null)
            return;
        if (_state == HotspotState.Activo)
            await StopHotspotAsync();
        else if (_state is HotspotState.Detenido or HotspotState.Error)
            await StartHotspotAsync();
    }

    private async Task StartHotspotAsync()
    {
        if (_backend is null || _busy)
            return;

        string ssid = SsidBox.Text.Trim();
        string password = GetPassword();
        if (HotspotValidation.ValidateSsid(ssid) is { } ssidError)
        {
            ShowMessage(ssidError, isError: true);
            SsidBox.Focus();
            return;
        }
        if (HotspotValidation.ValidatePassword(password) is { } passwordError)
        {
            ShowMessage(passwordError, isError: true);
            (ShowPasswordCheck.IsChecked == true
                ? (Control)PasswordTextBox
                : PasswordBox).Focus();
            return;
        }
        if (UpstreamCombo.Items.Count > 0 && SelectedConnection is null)
        {
            ShowMessage(
                "Selecciona una conexión a compartir. Si no aparece ninguna, " +
                "conecta el equipo a una red y pulsa «Actualizar».", isError: true);
            return;
        }

        HotspotSettings settings = CollectSettingsFromUi();
        if (settings.NetworkMode == NetworkMode.OwnNetwork
            && HotspotValidation.ValidateOwnNetwork(settings) is { } ownError)
        {
            ShowMessage(ownError, isError: true);
            OwnNetworkPanel.Visibility = Visibility.Visible;
            GatewayBox.Focus();
            return;
        }
        _busy = true;
        _state = HotspotState.Arrancando;
        UpdateStateUi();
        UpdateControls();
        try
        {
            HotspotStatusSnapshot snapshot =
                await _backend.StartAsync(settings, forceSubnetConflict: false);
            _settings = settings;
            ApplySnapshot(snapshot);
            ClearMessage();
            _logger.Info($"Hotspot activo desde la interfaz ({_backend.Mode}): " +
                         $"SSID «{settings.Ssid}».");
        }
        catch (HotspotException ex) when (IsServiceError(ex))
        {
            EnterNoServiceState(ex);
        }
        catch (HotspotException ex)
        {
            // Incluye HotspotActive: alguien arrancó el hotspot con otra
            // configuración; el sondeo siguiente pondrá el estado real.
            ShowMessage(ex.Message, isError: true);
            _logger.Error($"StartAsync: [{ex.Code}] {ex.Message}");
        }
        catch (Exception ex)
        {
            ShowMessage($"No se pudo iniciar el hotspot: {ex.Message}", isError: true);
            _logger.Error($"StartAsync: {ex}");
        }
        finally
        {
            _busy = false;
            UpdateControls();
        }

        await RefreshStatusAndClientsAsync();
        QueueDiagnostics();
    }

    private async Task StopHotspotAsync()
    {
        if (_backend is null || _busy)
            return;

        _busy = true;
        _state = HotspotState.Deteniendo;
        UpdateStateUi();
        UpdateControls();
        try
        {
            HotspotStatusSnapshot snapshot = await _backend.StopAsync();
            ApplySnapshot(snapshot);
            ClearMessage();
        }
        catch (HotspotException ex) when (IsServiceError(ex))
        {
            EnterNoServiceState(ex);
        }
        catch (HotspotException ex)
        {
            ShowMessage(ex.Message, isError: true);
            _logger.Error($"StopAsync: [{ex.Code}] {ex.Message}");
        }
        catch (Exception ex)
        {
            ShowMessage($"No se pudo detener el hotspot: {ex.Message}", isError: true);
            _logger.Error($"StopAsync: {ex}");
        }
        finally
        {
            _busy = false;
            UpdateControls();
        }

        await RefreshStatusAndClientsAsync();
        QueueDiagnostics();
    }

    // ------------------------------------------------------------------
    // Estado, sondeo y clientes
    // ------------------------------------------------------------------

    private async Task PollAsync()
    {
        if (_backend is null || _busy || _polling)
            return;
        await RefreshStatusAndClientsAsync();
    }

    private async Task RefreshStatusAndClientsAsync()
    {
        if (_backend is null || _polling)
            return;

        _polling = true;
        try
        {
            HotspotStatusSnapshot snapshot = await _backend.GetStatusAsync();
            bool stateChanged = snapshot.State != _state;
            ApplySnapshot(snapshot);

            IpcClientsResult clients =
                await _backend.GetClientsAsync(_preferences.ShowClientHistory);
            UpdateClientRows(clients.Clients);

            if (SelectedNetworkMode == NetworkMode.OwnNetwork
                || snapshot.NetworkMode == NetworkMode.OwnNetwork)
            {
                try
                {
                    IpcLeasesResult leases = await _backend.GetLeasesAsync();
                    _settings.DhcpReservations = leases.Reservations
                        .Select(r => new DhcpReservationSetting
                        {
                            MacAddress = r.MacAddress,
                            IpAddress = r.IpAddress,
                            Name = r.Name,
                        })
                        .ToList();
                    UpdateReservations(leases.Reservations);
                    UpdateDnsStatsText(await _backend.GetDnsStatsAsync());
                }
                catch (HotspotException ex) when (IsServiceError(ex))
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.Warn($"Sondeo DNS/leases: {ex.Message}");
                }
            }

            if (stateChanged && !_busy)
                QueueDiagnostics();
        }
        catch (HotspotException ex) when (IsServiceError(ex))
        {
            // El servicio se detuvo o dejó de responder con la app abierta:
            // mismo aviso que al abrir, sin perder lo que se estaba viendo.
            EnterNoServiceState(ex);
            ShowMessage(
                "Se perdió la conexión con el servicio Open Hotspot. " +
                "Si el hotspot estaba en marcha en el servicio, se habrá " +
                "detenido con él.", isError: true);
        }
        catch (Exception ex)
        {
            // Sondeo periódico: no interrumpir al usuario, solo registrar.
            _logger.Warn($"Sondeo de estado/clientes: {ex.Message}");
        }
        finally
        {
            _polling = false;
        }
    }

    private void ApplySnapshot(HotspotStatusSnapshot snapshot)
    {
        _snapshot = snapshot;
        _state = snapshot.State;
        UpdateStateUi();
        UpdateControls();
    }

    private void UpdateStateUi()
    {
        if (_backend is null)
            return;

        string ssid = _snapshot?.Ssid ?? SsidBox.Text.Trim();
        string upstream = _snapshot?.UpstreamConnectionName
                          ?? SelectedConnection?.Name ?? "—";

        switch (_state)
        {
            case HotspotState.Detenido:
                StateText.Text = "Detenido";
                StateDot.Fill = ThemeManager.Brush("StateOffBrush");
                StateDetailText.Text = _backend.Mode == BackendMode.Servicio
                    ? "El servicio está en marcha y listo para iniciar el hotspot."
                    : "Listo para iniciar el hotspot.";
                ToggleButton.Content = "Iniciar hotspot";
                break;
            case HotspotState.Arrancando:
                StateText.Text = "Arrancando…";
                StateDot.Fill = ThemeManager.Brush("StateBusyBrush");
                StateDetailText.Text = "Levantando el punto de acceso y compartiendo la conexión…";
                ToggleButton.Content = "Arrancando…";
                break;
            case HotspotState.Activo:
                StateText.Text = $"Activo — red «{ssid}» compartiendo «{upstream}»";
                StateDot.Fill = ThemeManager.Brush("StateOkBrush");
                string since = _snapshot?.StartedAt is { } startedAt
                    ? $"Desde las {startedAt.ToLocalTime():HH:mm} · "
                    : "";
                StateDetailText.Text =
                    $"{since}{_connectedCount} cliente(s) conectado(s)" +
                    (_snapshot?.DownstreamConnectionName is { } downstream
                        ? $" · adaptador «{downstream}»"
                        : "") +
                    (_snapshot?.NetworkMode == NetworkMode.OwnNetwork
                        ? $" · red propia (gateway {_snapshot.GatewayAddress}, " +
                          $"DHCP {(_snapshot.DhcpServerRunning ? "sí" : "no")}, " +
                          $"DNS {(_snapshot.DnsServerRunning ? "sí" : "no")})"
                        : " · ICS");
                ToggleButton.Content = "Detener hotspot";
                break;
            case HotspotState.Deteniendo:
                StateText.Text = "Deteniendo…";
                StateDot.Fill = ThemeManager.Brush("StateBusyBrush");
                StateDetailText.Text = "Apagando el punto de acceso y el uso compartido…";
                ToggleButton.Content = "Deteniendo…";
                break;
            case HotspotState.Error:
                StateText.Text = "Error — revisa el diagnóstico y el registro de actividad.";
                StateDot.Fill = ThemeManager.Brush("StateErrorBrush");
                StateDetailText.Text = "Puedes volver a intentarlo con «Iniciar hotspot».";
                ToggleButton.Content = "Iniciar hotspot";
                break;
        }
    }

    /// <summary>
    /// Habilita/deshabilita controles según modo, estado y ocupación. Con
    /// el hotspot activo, SSID/clave/upstream quedan deshabilitados (así
    /// no se llega al rechazo HotspotActive del servicio salvo carrera con
    /// otro cliente, que también se maneja al iniciar/guardar).
    /// </summary>
    private void UpdateControls()
    {
        bool hasBackend = _backend is not null;
        bool editable = hasBackend && !_busy
                        && _state is HotspotState.Detenido or HotspotState.Error;

        SsidBox.IsEnabled = editable;
        PasswordBox.IsEnabled = editable;
        PasswordTextBox.IsEnabled = editable;
        GenerateButton.IsEnabled = editable;
        UpstreamCombo.IsEnabled = editable;
        RefreshButton.IsEnabled = editable;
        ShowPasswordCheck.IsEnabled = hasBackend;

        NetworkModeCombo.IsEnabled = editable;
        GatewayBox.IsEnabled = editable;
        PoolStartBox.IsEnabled = editable;
        PoolEndBox.IsEnabled = editable;
        LocalDomainBox.IsEnabled = editable;
        DnsUpstreamAutoCheck.IsEnabled = editable;
        DnsUpstreamBox.IsEnabled = editable
            && DnsUpstreamAutoCheck.IsChecked != true;
        DnsBlockingCheck.IsEnabled = editable;
        BlockResponseCombo.IsEnabled = editable;
        BlocklistPathBox.IsEnabled = editable;
        BlocklistBrowseButton.IsEnabled = editable;
        BlocklistReloadButton.IsEnabled = hasBackend && !_busy;

        // Autoarranques: editables también con el hotspot activo.
        AutoStartServiceCheck.IsEnabled = hasBackend && !_busy;
        AutoStartAppCheck.IsEnabled = hasBackend && !_busy;

        ToggleButton.IsEnabled = hasBackend && !_busy
            && _state is HotspotState.Detenido or HotspotState.Error
                or HotspotState.Activo;

        ActiveConfigHint.Visibility =
            hasBackend && _state is HotspotState.Activo or HotspotState.Arrancando
                ? Visibility.Visible
                : Visibility.Collapsed;

        ClientsList.IsEnabled = hasBackend;
        ApplyQrVisibility();
    }

    private void Backend_WarningRaised(object? sender, DiagnosticWarning warning) =>
        Dispatcher.InvokeAsync(() => ShowMessage(
            warning.IsBlocking ? $"[Bloqueante] {warning.Message}" : warning.Message,
            isError: warning.IsBlocking));

    private void ShowHistoryCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing)
            return;
        _preferences.ShowClientHistory = ShowHistoryCheck.IsChecked == true;
        _preferences.Save();
        _ = RefreshStatusAndClientsAsync();
    }

    /// <summary>
    /// Reconcilia las filas de clientes por MAC sin recrearlas: así un
    /// nombre a medio editar (o el foco) sobrevive al sondeo de 3 s.
    /// Conectados primero; el historial no conectado va atenuado.
    /// </summary>
    private void UpdateClientRows(IReadOnlyList<HotspotClient> clients)
    {
        DateTimeOffset now = DateTimeOffset.Now;
        var ordered = clients
            .OrderByDescending(c => c.IsConnected)
            .ThenBy(c => c.ConnectedSince ?? c.FirstSeen)
            .ThenByDescending(c => c.HistoryLastSeen ?? c.LastSeen)
            .ToList();

        var wanted = new HashSet<string>(
            ordered.Select(c => c.MacAddress), StringComparer.OrdinalIgnoreCase);
        for (int i = Clients.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(Clients[i].Mac))
                Clients.RemoveAt(i);
        }

        for (int i = 0; i < ordered.Count; i++)
        {
            HotspotClient client = ordered[i];
            ClientRow? row = Clients.FirstOrDefault(r =>
                string.Equals(r.Mac, client.MacAddress, StringComparison.OrdinalIgnoreCase));
            if (row is null)
            {
                row = new ClientRow(client, now);
                Clients.Insert(Math.Min(i, Clients.Count), row);
            }
            else
            {
                row.Update(client, now);
                int currentIndex = Clients.IndexOf(row);
                if (currentIndex != i)
                    Clients.Move(currentIndex, i);
            }
        }

        foreach (ClientRow row in Clients)
            row.SetReservation(_reservationsByMac.GetValueOrDefault(row.Mac));
        _connectedCount = ordered.Count(c => c.IsConnected);
        ClientsTitle.Text = "Clientes";
        ClientsSubtitle.Text = _state == HotspotState.Activo
            ? $"{_connectedCount} conectado(s)" +
              (_preferences.ShowClientHistory
                  ? $" · {ordered.Count} en total con historial"
                  : "")
            : _preferences.ShowClientHistory
                ? $"{ordered.Count} dispositivo(s) en el historial"
                : "El hotspot está detenido";

        ClientsEmptyText.Text = _preferences.ShowClientHistory
            ? "Todavía no se conoce ningún dispositivo. Cuando alguien se " +
              "conecte al hotspot aparecerá aquí y quedará en el historial."
            : "Sin clientes en esta sesión. Activa «Mostrar historial» para " +
              "ver dispositivos de sesiones anteriores.";
        ClientsEmptyText.Visibility =
            ordered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_state == HotspotState.Activo)
            UpdateStateUi(); // refresca el contador de conectados
    }

    // Renombrar clientes -------------------------------------------------

    private async void ClientRenameButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ClientRow row)
            await CommitRenameAsync(row);
    }

    private async void ClientNameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ClientRow row)
            return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await CommitRenameAsync(row);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            row.Revert();
        }
    }

    private async void ClientNameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ClientRow row && row.IsDirty)
            await CommitRenameAsync(row);
    }

    private async Task CommitRenameAsync(ClientRow row)
    {
        // LostFocus y el botón «Guardar nombre» pueden disparar a la vez.
        if (_backend is null || !row.IsDirty || !_renamesInFlight.Add(row.Mac))
            return;

        string? name = string.IsNullOrWhiteSpace(row.EditedName)
            ? null
            : row.EditedName.Trim();
        try
        {
            HotspotClient updated = await _backend.RenameClientAsync(row.Mac, name);
            row.Update(updated, DateTimeOffset.Now, forceName: true);
            ClearMessage();
            _logger.Info(name is null
                ? $"Nombre retirado para el cliente {row.Mac} desde la app."
                : $"Cliente {row.Mac} renombrado desde la app.");
        }
        catch (HotspotException ex) when (IsServiceError(ex))
        {
            EnterNoServiceState(ex);
        }
        catch (Exception ex)
        {
            // Se conserva el texto editado para poder corregirlo.
            ShowMessage($"No se pudo renombrar el cliente: {ex.Message}", isError: true);
            _logger.Warn($"Renombrar cliente {row.Mac}: {ex.Message}");
        }
        finally
        {
            _renamesInFlight.Remove(row.Mac);
        }
    }

    private async void ClientReserveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_backend is null
            || (sender as FrameworkElement)?.DataContext is not ClientRow row)
        {
            return;
        }
        try
        {
            IpcReservationsResult result = row.IsReserved
                ? await _backend.UnreserveClientAsync(row.Mac)
                : await _backend.ReserveClientAsync(
                    row.Mac, row.IpAddress, row.DisplayName);
            _settings.DhcpReservations = result.Reservations
                .Select(r => new DhcpReservationSetting
                {
                    MacAddress = r.MacAddress,
                    IpAddress = r.IpAddress,
                    Name = r.Name,
                })
                .ToList();
            UpdateReservations(result.Reservations);
            ShowMessage(result.Message, isError: false);
            _logger.Info($"Reserva DHCP desde la app para {row.Mac}: {result.Message}");
        }
        catch (HotspotException ex) when (IsServiceError(ex))
        {
            EnterNoServiceState(ex);
        }
        catch (Exception ex)
        {
            ShowMessage($"No se pudo cambiar la reserva: {ex.Message}", isError: true);
            _logger.Warn($"Reserva cliente {row.Mac}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Diagnóstico
    // ------------------------------------------------------------------

    private void RecheckDiagnosticsButton_Click(object sender, RoutedEventArgs e) =>
        QueueDiagnostics();

    private void QueueDiagnostics()
    {
        if (_diagnosing)
        {
            _diagnosticsQueued = true;
            return;
        }
        _ = RunDiagnosticsLoopAsync();
    }

    private async Task RunDiagnosticsLoopAsync()
    {
        _diagnosing = true;
        RecheckDiagnosticsButton.IsEnabled = false;
        DiagnosticsSummaryText.Text = "Comprobando…";
        try
        {
            do
            {
                _diagnosticsQueued = false;
                await RunDiagnosticsOnceAsync();
            }
            while (_diagnosticsQueued);
        }
        finally
        {
            _diagnosing = false;
            RecheckDiagnosticsButton.IsEnabled = true;
        }
    }

    private async Task RunDiagnosticsOnceAsync()
    {
        string? upstream = SelectedConnection?.Name
                           ?? _settings.UpstreamConnectionName;
        HotspotSettings diagSettings;
        try
        {
            diagSettings = CollectSettingsFromUi();
        }
        catch
        {
            diagSettings = CloneSettings(_settings);
            diagSettings.NetworkMode = SelectedNetworkMode;
        }
        IReadOnlyList<DiagnosticCheck> checks;
        try
        {
            checks = _backend is not null
                ? await _backend.GetDiagnosticsAsync(upstream, diagSettings)
                : await Task.Run(() => HotspotDiagnostics.RunAll(
                    upstream, _logger, settings: diagSettings));
        }
        catch (HotspotException ex) when (IsServiceError(ex))
        {
            EnterNoServiceState(ex);
            return;
        }
        catch (Exception ex)
        {
            DiagnosticsSummaryText.Text = "No se pudo ejecutar el diagnóstico.";
            ShowMessage($"No se pudo ejecutar el diagnóstico: {ex.Message}",
                        isError: true);
            _logger.Warn($"Diagnóstico: {ex.Message}");
            return;
        }

        Diagnostics.Clear();
        foreach (DiagnosticCheck check in checks)
            Diagnostics.Add(new DiagnosticRow(check));

        int errors = checks.Count(c => c.Severity == DiagnosticSeverity.Error);
        int warnings = checks.Count(c => c.Severity == DiagnosticSeverity.Aviso);
        DiagnosticsSummaryText.Text = errors > 0
            ? $"{errors} error(es) que impiden arrancar o compartir internet" +
              (warnings > 0 ? $" y {warnings} aviso(s)." : ".")
            : warnings > 0
                ? $"Sin errores bloqueantes; {warnings} aviso(s) a revisar."
                : "Todo correcto.";
    }

    // ------------------------------------------------------------------
    // Tema
    // ------------------------------------------------------------------

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing)
            return;
        string? tag = (ThemeCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        _preferences.Theme = tag switch
        {
            "Claro" => AppTheme.Claro,
            "Oscuro" => AppTheme.Oscuro,
            _ => AppTheme.Sistema,
        };
        _preferences.Save();
        ApplyThemeAndRefresh();
    }

    private void ApplyThemeAndRefresh()
    {
        ThemeManager.Apply(_preferences.Theme, this);
        if (_backend is not null)
            UpdateStateUi(); // el punto de estado se pinta desde código
        else
            StateDot.Fill = ThemeManager.Brush("StateErrorBrush");
        if (MessageBorder.Visibility == Visibility.Visible)
            ShowMessage(MessageText.Text, _messageIsError);
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_preferences.Theme != AppTheme.Sistema)
            return;
        Dispatcher.InvokeAsync(ApplyThemeAndRefresh);
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        // Red de seguridad: si el tema de Windows cambió sin aviso, al
        // volver a la ventana se reaplica (solo en modo «Sistema»).
        if (_preferences.Theme == AppTheme.Sistema && !_initializing)
            ApplyThemeAndRefresh();
    }

    // ------------------------------------------------------------------
    // Mensajes
    // ------------------------------------------------------------------

    private void ShowMessage(string text, bool isError)
    {
        _messageIsError = isError;
        MessageText.Text = text;
        MessageText.Foreground = ThemeManager.Brush(
            isError ? "ErrorTextBrush" : "NoticeTextBrush");
        MessageBorder.Background = ThemeManager.Brush(
            isError ? "ErrorSurfaceBrush" : "NoticeBrush");
        MessageBorder.BorderBrush = ThemeManager.Brush(
            isError ? "ErrorBorderBrush" : "NoticeBorderBrush");
        MessageBorder.Visibility = Visibility.Visible;
    }

    private void ClearMessage()
    {
        MessageText.Text = "";
        MessageBorder.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------------
    // Cierre
    // ------------------------------------------------------------------

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_allowClose || _closing)
        {
            base.OnClosing(e);
            return;
        }

        // Guardar preferencias y ajustes antes de cerrar; en modo directo,
        // además, detener el hotspot limpiamente (fase 1). En modo
        // servicio el hotspot sigue en marcha: no se toca.
        e.Cancel = true;
        _closing = true;
        _preferences.Save();

        try
        {
            if (_backend is { Mode: BackendMode.Servicio })
            {
                if (!_busy)
                {
                    // Con el hotspot activo solo se guardan los
                    // autoarranques (saveSettings rechazaría el resto).
                    HotspotSettings toSave =
                        _state is HotspotState.Activo or HotspotState.Arrancando
                            ? CollectAutoStartSettings()
                            : CollectSettingsFromUi();
                    _settings = await _backend.SaveSettingsAsync(toSave);
                }
            }
            else if (_backend is { Mode: BackendMode.Directo })
            {
                try
                {
                    _settings = await _backend.SaveSettingsAsync(
                        CollectSettingsFromUi());
                }
                catch (Exception ex)
                {
                    _logger.Warn($"Guardar ajustes al cerrar: {ex.Message}");
                }

                while (_busy)
                    await Task.Delay(200);
                if (_state is HotspotState.Activo or HotspotState.Arrancando)
                    await StopHotspotAsync();
            }
        }
        catch (Exception ex)
        {
            // Cerrar no debe quedarse bloqueado por un guardado fallido.
            _logger.Warn($"Cierre de la ventana: {ex.Message}");
        }

        _allowClose = true;
        try { Close(); }
        catch (InvalidOperationException) { /* ya estaba cerrada */ }
    }

    protected override void OnClosed(EventArgs e)
    {
        _pollTimer.Stop();
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        Activated -= OnWindowActivated;
        if (_backend is not null)
        {
            _backend.WarningRaised -= Backend_WarningRaised;
            _backend.Dispose();
            _backend = null;
        }
        base.OnClosed(e);
    }

    // ------------------------------------------------------------------
    // Modelos de presentación
    // ------------------------------------------------------------------

    private sealed class ConnectionItem
    {
        public ConnectionItem(ConnectionInfo info) => Info = info;

        public ConnectionInfo Info { get; }

        public override string ToString()
        {
            string text = $"{Info.Name} — {Info.DeviceName}";
            if (!Info.IsConnected)
                text += " (sin conexión)";
            if (!Info.IsUpstreamCandidate)
                text += " · no candidata a compartir";
            return text;
        }
    }

    /// <summary>Fila de diagnóstico: título, severidad y mensaje accionable.</summary>
    public sealed class DiagnosticRow
    {
        public DiagnosticRow(DiagnosticCheck check)
        {
            Title = check.Title;
            SeverityKey = check.Severity.ToString();
            Message = check.Message;
        }

        public string Title { get; }
        public string SeverityKey { get; }
        public string Message { get; }
    }

    /// <summary>
    /// Fila de cliente con nombre editable. Se actualiza en sitio en cada
    /// sondeo; si el usuario está editando el nombre (IsDirty), su texto
    /// no se pisa.
    /// </summary>
    public sealed class ClientRow : INotifyPropertyChanged
    {
        private string _editedName = "";
        private string? _customName;
        private string _placeholderName = "Sin nombre";
        private string _vendorLine = "";
        private string _statusLine = "";
        private bool _isConnected;
        private string? _reservedIp;

        public ClientRow(HotspotClient client, DateTimeOffset now)
        {
            Mac = client.MacAddress;
            Update(client, now, forceName: true);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Mac { get; }

        /// <summary>IP actual conocida del cliente (para reservarla).</summary>
        public string? IpAddress { get; private set; }

        /// <summary>Nombre a mostrar (personalizado o detectado).</summary>
        public string? DisplayName { get; private set; }

        public bool IsReserved => _reservedIp is not null;

        public string ReserveButtonText =>
            _reservedIp is not null ? $"Quitar reserva ({_reservedIp})" : "Reservar IP";

        public void SetReservation(string? reservedIp)
        {
            if (_reservedIp == reservedIp)
                return;
            _reservedIp = reservedIp;
            Raise(nameof(IsReserved));
            Raise(nameof(ReserveButtonText));
        }

        public string EditedName
        {
            get => _editedName;
            set
            {
                if (_editedName == value)
                    return;
                _editedName = value;
                Raise(nameof(EditedName));
                Raise(nameof(IsDirty));
            }
        }

        public bool IsDirty =>
            !string.Equals(_editedName.Trim(), _customName ?? "",
                           StringComparison.Ordinal);

        public string PlaceholderName
        {
            get => _placeholderName;
            private set => Set(ref _placeholderName, value, nameof(PlaceholderName));
        }

        public string VendorLine
        {
            get => _vendorLine;
            private set => Set(ref _vendorLine, value, nameof(VendorLine));
        }

        public string StatusLine
        {
            get => _statusLine;
            private set => Set(ref _statusLine, value, nameof(StatusLine));
        }

        public bool IsConnected
        {
            get => _isConnected;
            private set
            {
                if (_isConnected == value)
                    return;
                _isConnected = value;
                Raise(nameof(IsConnected));
                Raise(nameof(ConnectionLabel));
                Raise(nameof(RowOpacity));
            }
        }

        public string ConnectionLabel => _isConnected ? "Conectado" : "Historial";

        /// <summary>Historial no conectado, atenuado.</summary>
        public double RowOpacity => _isConnected ? 1.0 : 0.55;

        public void Revert() => EditedName = _customName ?? "";

        public void Update(HotspotClient client, DateTimeOffset now,
                           bool forceName = false)
        {
            _customName = client.CustomName;
            if (forceName || !IsDirty)
                EditedName = client.CustomName ?? "";
            Raise(nameof(IsDirty));

            PlaceholderName = !string.IsNullOrWhiteSpace(client.DeviceName)
                ? client.DeviceName
                : client.IsRandomizedMac
                    ? "Dispositivo (MAC aleatoria)"
                    : client.Vendor ?? "Sin nombre";

            string vendor = client.IsRandomizedMac
                ? "MAC aleatoria"
                : client.Vendor ?? "Fabricante desconocido";
            IpAddress = string.IsNullOrWhiteSpace(client.IpAddress)
                ? null
                : client.IpAddress;
            DisplayName = client.Name;
            string ip = IpAddress ?? "sin IP conocida";
            VendorLine = $"{vendor} · {ip} · {client.MacAddress}";

            IsConnected = client.IsConnected;
            string times = client.TimesSeen switch
            {
                <= 0 => "",
                1 => " · visto 1 vez",
                _ => $" · visto {client.TimesSeen} veces",
            };
            if (client.IsConnected)
            {
                string since = client.ConnectedSince is { } connectedSince
                    ? $"Conectado desde las {connectedSince.ToLocalTime():HH:mm}"
                    : "Conectado";
                string session = client.SessionSeconds >= 60
                    ? $" · sesión de {FormatDuration(TimeSpan.FromSeconds(client.SessionSeconds))}"
                    : " · sesión de menos de 1 min";
                StatusLine = since + session + times;
            }
            else
            {
                DateTimeOffset lastSeen = client.HistoryLastSeen ?? client.LastSeen;
                StatusLine =
                    $"Última vez: {FormatWhen(lastSeen, now)} ({FormatRelative(lastSeen, now)})"
                    + times;
            }
        }

        private void Set(ref string field, string value, string propertyName)
        {
            if (field == value)
                return;
            field = value;
            Raise(propertyName);
        }

        private void Raise(string propertyName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    // ------------------------------------------------------------------
    // Formato de tiempos (español)
    // ------------------------------------------------------------------

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalDays >= 1)
            return $"{(int)duration.TotalDays} día(s) {duration.Hours} h";
        if (duration.TotalHours >= 1)
            return $"{(int)duration.TotalHours} h {duration.Minutes:00} min";
        return $"{Math.Max(1, (int)duration.TotalMinutes)} min";
    }

    private static string FormatWhen(DateTimeOffset when, DateTimeOffset now)
    {
        DateTime local = when.ToLocalTime().DateTime;
        if (local.Date == now.ToLocalTime().Date)
            return $"hoy a las {local:HH:mm}";
        if (local.Date == now.ToLocalTime().Date.AddDays(-1))
            return $"ayer a las {local:HH:mm}";
        return local.ToString("dd/MM/yyyy HH:mm");
    }

    private static string FormatRelative(DateTimeOffset when, DateTimeOffset now)
    {
        TimeSpan ago = now - when;
        if (ago < TimeSpan.FromMinutes(1))
            return "hace unos segundos";
        if (ago < TimeSpan.FromHours(1))
            return $"hace {(int)ago.TotalMinutes} min";
        if (ago < TimeSpan.FromDays(1))
            return $"hace {(int)ago.TotalHours} h {ago.Minutes:00} min";
        return $"hace {(int)ago.TotalDays} día(s)";
    }
}
