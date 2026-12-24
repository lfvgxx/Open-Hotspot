using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using OpenHotspot.Core;

namespace OpenHotspot.App;

/// <summary>
/// Ventana principal de Open Hotspot (fase 1).
///
/// Decisiones de esta fase:
/// - Code-behind directo contra <see cref="HotspotEngine"/>, sin frameworks
///   MVVM externos: la ventana es una sola y el estado es pequeño.
/// - Al cerrar la ventana con el hotspot activo, se detiene limpiamente
///   (sin preguntar) y después se cierra. Así no queda ICS a medias.
/// - Sin código QR de unión todavía: generarlo bien exige una librería
///   (no se usan paquetes NuGet externos en esta fase) y no se mete una
///   implementación casera dudosa. Queda anotado como pendiente.
/// </summary>
public partial class MainWindow : Window
{
    private readonly HotspotLogger _logger = new();
    private readonly HotspotEngine _engine;
    private readonly DispatcherTimer _clientsTimer;
    private HotspotSettings _settings = new();

    private bool _populatingConnections;
    private bool _busy;        // arranque/parada en curso desde la UI
    private bool _allowClose;  // ya se detuvo el hotspot al cerrar

    public MainWindow()
    {
        InitializeComponent();

        _engine = new HotspotEngine(_logger);
        _engine.StateChanged += Engine_StateChanged;
        _engine.WarningRaised += Engine_WarningRaised;
        _engine.ClientSeen += Engine_ClientSeen;

        _clientsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _clientsTimer.Tick += (_, _) => RefreshClients();

        LogPathText.Text = $"Registro de actividad: {_logger.LogFilePath}";

        LoadSettingsIntoUi();
        RefreshConnections();
        ApplyState(_engine.State);
    }

    // ------------------------------------------------------------------
    // Ajustes
    // ------------------------------------------------------------------

    private void LoadSettingsIntoUi()
    {
        try
        {
            _settings = SettingsStore.Load();
        }
        catch (Exception ex)
        {
            _settings = new HotspotSettings();
            ShowNotice($"No se pudieron cargar los ajustes guardados: {ex.Message}");
            _logger.Warn($"Error cargando ajustes: {ex.Message}");
        }

        SsidBox.Text = _settings.Ssid;
        SetPassword(_settings.Password);
        AutoStartCheck.IsChecked = _settings.AutoStartHotspot;
    }

    /// <summary>Vuelca la UI en los ajustes y los guarda. Devuelve los ajustes.</summary>
    private HotspotSettings SaveSettingsFromUi()
    {
        _settings.Ssid = SsidBox.Text.Trim();
        _settings.Password = GetPassword();
        _settings.UpstreamConnectionName = SelectedConnection?.Name;
        _settings.AutoStartHotspot = AutoStartCheck.IsChecked == true;
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Error guardando ajustes: {ex.Message}");
            ShowNotice($"No se pudieron guardar los ajustes: {ex.Message}");
        }
        return _settings;
    }

    // ------------------------------------------------------------------
    // Conexiones y diagnóstico
    // ------------------------------------------------------------------

    private ConnectionInfo? SelectedConnection =>
        (UpstreamCombo.SelectedItem as ConnectionItem)?.Info;

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshConnections();

    private void RefreshConnections()
    {
        string? previouslySelected = SelectedConnection?.Name ?? _settings.UpstreamConnectionName;

        IReadOnlyList<ConnectionInfo> connections;
        try
        {
            connections = _engine.ListConnections();
        }
        catch (HotspotException ex)
        {
            // P. ej. sin elevación o ICS no disponible: se muestra, no se crashea.
            _populatingConnections = true;
            UpstreamCombo.Items.Clear();
            _populatingConnections = false;
            ShowNotice(ex.Message);
            _logger.Warn($"ListConnections: [{ex.Code}] {ex.Message}");
            return;
        }
        catch (Exception ex)
        {
            _populatingConnections = true;
            UpstreamCombo.Items.Clear();
            _populatingConnections = false;
            ShowNotice($"No se pudieron listar las conexiones: {ex.Message}");
            _logger.Error($"ListConnections: {ex}");
            return;
        }

        // Candidatas a compartir primero; dentro de cada grupo, conectadas
        // primero y luego por nombre.
        var ordered = connections
            .OrderByDescending(c => c.IsUpstreamCandidate)
            .ThenByDescending(c => c.IsConnected)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new ConnectionItem(c))
            .ToList();

        _populatingConnections = true;
        UpstreamCombo.Items.Clear();
        foreach (var item in ordered)
            UpstreamCombo.Items.Add(item);

        // Preselección: la guardada; si no está, la primera candidata;
        // si no hay candidatas, la primera de la lista.
        UpstreamCombo.SelectedItem =
            ordered.FirstOrDefault(i => string.Equals(
                i.Info.Name, previouslySelected, StringComparison.OrdinalIgnoreCase))
            ?? ordered.FirstOrDefault(i => i.Info.IsUpstreamCandidate)
            ?? ordered.FirstOrDefault();
        _populatingConnections = false;

        UpdateDiagnostics();
    }

    private void UpstreamCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_populatingConnections)
            UpdateDiagnostics();
    }

    private void UpdateDiagnostics()
    {
        try
        {
            var warnings = _engine.CheckDiagnostics(SelectedConnection?.Name);
            if (warnings.Count == 0)
            {
                ShowNotice("Sin avisos.");
                return;
            }

            ShowNotice(string.Join(Environment.NewLine, warnings.Select(w =>
                w.IsBlocking ? $"• [Bloqueante] {w.Message}" : $"• {w.Message}")));
        }
        catch (HotspotException ex)
        {
            ShowNotice(ex.Message);
            _logger.Warn($"CheckDiagnostics: [{ex.Code}] {ex.Message}");
        }
        catch (Exception ex)
        {
            ShowNotice($"No se pudo ejecutar el diagnóstico: {ex.Message}");
            _logger.Error($"CheckDiagnostics: {ex}");
        }
    }

    // ------------------------------------------------------------------
    // Clave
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
    }

    private void GenerateButton_Click(object sender, RoutedEventArgs e) =>
        SetPassword(PasswordGenerator.Generate());

    // ------------------------------------------------------------------
    // Iniciar / detener
    // ------------------------------------------------------------------

    private async void ToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        if (_engine.State == HotspotState.Activo)
            await StopHotspotAsync();
        else if (_engine.State is HotspotState.Detenido or HotspotState.Error)
            await StartHotspotAsync();
    }

    private async Task StartHotspotAsync()
    {
        string ssid = SsidBox.Text.Trim();
        string password = GetPassword();

        if (HotspotValidation.ValidateSsid(ssid) is { } ssidError)
        {
            ShowNotice(ssidError);
            SsidBox.Focus();
            return;
        }

        if (HotspotValidation.ValidatePassword(password) is { } passwordError)
        {
            ShowNotice(passwordError);
            (ShowPasswordCheck.IsChecked == true ? (Control)PasswordTextBox : PasswordBox).Focus();
            return;
        }

        if (SelectedConnection is null)
        {
            ShowNotice("Selecciona una conexión a compartir. Si no aparece ninguna, " +
                       "conecta el equipo a una red y pulsa «Actualizar».");
            return;
        }

        var settings = SaveSettingsFromUi();

        _busy = true;
        ApplyState(HotspotState.Arrancando);
        try
        {
            await _engine.StartAsync(settings);
            _logger.Info($"Hotspot activo desde la interfaz: SSID «{settings.Ssid}».");
        }
        catch (HotspotException ex)
        {
            ShowNotice(ex.Message);
            _logger.Error($"StartAsync: [{ex.Code}] {ex.Message}");
        }
        catch (Exception ex)
        {
            ShowNotice($"No se pudo iniciar el hotspot: {ex.Message}");
            _logger.Error($"StartAsync: {ex}");
        }
        finally
        {
            _busy = false;
            ApplyState(_engine.State);
        }
    }

    private async Task StopHotspotAsync()
    {
        _busy = true;
        ApplyState(HotspotState.Deteniendo);
        try
        {
            await _engine.StopAsync();
        }
        catch (HotspotException ex)
        {
            ShowNotice(ex.Message);
            _logger.Error($"StopAsync: [{ex.Code}] {ex.Message}");
        }
        catch (Exception ex)
        {
            ShowNotice($"No se pudo detener el hotspot: {ex.Message}");
            _logger.Error($"StopAsync: {ex}");
        }
        finally
        {
            _busy = false;
            ApplyState(_engine.State);
        }
    }

    // ------------------------------------------------------------------
    // Estado, eventos del motor y clientes
    // ------------------------------------------------------------------

    private void Engine_StateChanged(object? sender, HotspotState state) =>
        Dispatcher.InvokeAsync(() => ApplyState(state));

    private void Engine_WarningRaised(object? sender, DiagnosticWarning warning) =>
        Dispatcher.InvokeAsync(() =>
        {
            string line = warning.IsBlocking
                ? $"• [Bloqueante] {warning.Message}"
                : $"• {warning.Message}";
            ShowNotice(NoticeText.Text is "Sin avisos." or ""
                ? line
                : line + Environment.NewLine + NoticeText.Text);
        });

    private void Engine_ClientSeen(object? sender, HotspotClient client) =>
        Dispatcher.InvokeAsync(RefreshClients);

    private void ApplyState(HotspotState state)
    {
        bool editable = state is HotspotState.Detenido or HotspotState.Error;

        SsidBox.IsEnabled = editable;
        PasswordBox.IsEnabled = editable;
        PasswordTextBox.IsEnabled = editable;
        ShowPasswordCheck.IsEnabled = editable;
        GenerateButton.IsEnabled = editable;
        UpstreamCombo.IsEnabled = editable;
        RefreshButton.IsEnabled = editable;
        AutoStartCheck.IsEnabled = editable;

        switch (state)
        {
            case HotspotState.Detenido:
                StateText.Text = "Detenido";
                StateDot.Fill = Brushes.Gray;
                ToggleButton.Content = "Iniciar hotspot";
                ToggleButton.IsEnabled = !_busy;
                break;
            case HotspotState.Arrancando:
                StateText.Text = "Arrancando…";
                StateDot.Fill = Brushes.DarkOrange;
                ToggleButton.Content = "Arrancando…";
                ToggleButton.IsEnabled = false;
                break;
            case HotspotState.Activo:
                string upstream = _engine.UpstreamConnectionName
                                  ?? SelectedConnection?.Name ?? "—";
                StateText.Text = $"Activo — red «{SsidBox.Text.Trim()}» compartiendo «{upstream}»";
                StateDot.Fill = Brushes.SeaGreen;
                ToggleButton.Content = "Detener hotspot";
                ToggleButton.IsEnabled = !_busy;
                break;
            case HotspotState.Deteniendo:
                StateText.Text = "Deteniendo…";
                StateDot.Fill = Brushes.DarkOrange;
                ToggleButton.Content = "Deteniendo…";
                ToggleButton.IsEnabled = false;
                break;
            case HotspotState.Error:
                StateText.Text = "Error — revisa los avisos y el registro de actividad.";
                StateDot.Fill = Brushes.Firebrick;
                ToggleButton.Content = "Iniciar hotspot";
                ToggleButton.IsEnabled = !_busy;
                break;
        }

        if (state == HotspotState.Activo)
        {
            RefreshClients();
            _clientsTimer.Start();
        }
        else
        {
            _clientsTimer.Stop();
            if (state == HotspotState.Detenido)
            {
                ClientsList.Items.Clear();
                ClientsTitle.Text = "Clientes conectados (0)";
            }
        }
    }

    private void RefreshClients()
    {
        if (_engine.State != HotspotState.Activo)
            return;

        IReadOnlyList<HotspotClient> clients;
        try
        {
            clients = _engine.GetClients();
        }
        catch (Exception ex)
        {
            // Refresco periódico: no interrumpir al usuario, solo registrar.
            _logger.Warn($"GetClients: {ex.Message}");
            return;
        }

        ClientsList.Items.Clear();
        foreach (var client in clients.OrderBy(c => c.FirstSeen))
            ClientsList.Items.Add(new ClientRow(client));
        ClientsTitle.Text = $"Clientes conectados ({clients.Count})";
    }

    private void ShowNotice(string text) => NoticeText.Text = text;

    // ------------------------------------------------------------------
    // Apertura / cierre
    // ------------------------------------------------------------------

    protected override async void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);

        // Arranque automático solo una vez, al abrir, si el ajuste lo pide.
        if (!_autoStartAttempted && AutoStartCheck.IsChecked == true
            && _engine.State == HotspotState.Detenido)
        {
            _autoStartAttempted = true;
            await StartHotspotAsync();
        }
    }

    private bool _autoStartAttempted;

    protected override async void OnClosing(CancelEventArgs e)
    {
        // Guardar siempre al cerrar.
        SaveSettingsFromUi();

        // Con el hotspot activo (o arrancando), detenerlo limpiamente antes
        // de cerrar, sin preguntar: dejar ICS a medias sería peor.
        if (!_allowClose && _engine.State is HotspotState.Activo or HotspotState.Arrancando)
        {
            e.Cancel = true;
            // Si hay un arranque en curso desde la UI, esperar a que termine
            // antes de pedir la parada, para no solapar operaciones.
            while (_busy)
                await Task.Delay(200);
            if (_engine.State == HotspotState.Activo)
                await StopHotspotAsync();
            _allowClose = true;
            Close();
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _clientsTimer.Stop();
        _engine.StateChanged -= Engine_StateChanged;
        _engine.WarningRaised -= Engine_WarningRaised;
        _engine.ClientSeen -= Engine_ClientSeen;
        _engine.Dispose();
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

    private sealed class ClientRow
    {
        public ClientRow(HotspotClient client)
        {
            Mac = client.MacAddress;
            Ip = client.IpAddress ?? "—";
            Name = string.IsNullOrWhiteSpace(client.Name) ? "—" : client.Name;

            var elapsed = DateTimeOffset.Now - client.FirstSeen;
            string ago = elapsed.TotalHours >= 1
                ? $"hace {(int)elapsed.TotalHours} h {elapsed.Minutes:00} min"
                : elapsed.TotalMinutes >= 1
                    ? $"hace {(int)elapsed.TotalMinutes} min"
                    : "hace unos segundos";
            Since = $"{client.FirstSeen.ToLocalTime():HH:mm:ss} ({ago})";
        }

        public string Mac { get; }
        public string Ip { get; }
        public string Name { get; }
        public string Since { get; }
    }
}
