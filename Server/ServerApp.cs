using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using NAudio.Wave;
using Spectre.Console;
using Spectre.Console.Rendering;
using ListenerSound.Models;
using ListenerSound.Common;

namespace ListenerSound.Server;

public class ServerApp
{
    private readonly ServerConfig _config;
    private readonly string _configPath;
    private readonly string _settingsPath;
    private readonly bool _startHidden;
    private volatile TcpListener? _listener;
    private CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, ClientState> _clients = [];
    private readonly List<string> _logEntries = [];
    private readonly object _logLock = new();
    private string[] _localIps = [];
    private readonly ConcurrentDictionary<string, DateTime> _lastSchedulePlay = [];
    private readonly SemaphoreSlim _audioGate = new(1, 1);
    private readonly object _configLock = new();
    private WindowsTray? _tray;
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".aif", ".aiff"
    };
    private const string ManualAudioOption = "__manual__";
    private const string CancelAudioOption = "__cancel__";
    private sealed record AudioOption(string Value, string Label);

    public ServerApp(ServerConfig config, string configPath, string settingsPath, bool startHidden = false)
    {
        _config = config;
        _configPath = configPath;
        _settingsPath = settingsPath;
        _startHidden = startHidden;
    }

    public async Task RunAsync()
    {
        _tray = new WindowsTray(relaunchMode: "server", startHidden: _startHidden);
        _tray.ExitRequested += () => _cts.Cancel();
        _tray.Start();

        _localIps = GetLocalIPv4Addresses();

        // Al relanzarse en segundo plano el proceso anterior todavía puede estar
        // terminándose y reteniendo el puerto: reintentar el bind brevemente.
        var bindDeadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                _listener = new TcpListener(IPAddress.Any, _config.Port);
                _listener.Start();
                break;
            }
            catch (SocketException) when (_startHidden && DateTime.UtcNow < bindDeadline)
            {
                await Task.Delay(200);
            }
        }

        var ipList = string.Join(", ", _localIps.Select(ip => $"[cyan]{ip}[/]"));
        AddLog($"[cyan]Servidor iniciado[/] en puerto [yellow]{_config.Port}[/]");
        AddLog($"IPs locales: {ipList}");
        AddLog($"[cyan]{_config.Clients.Count}[/] cliente(s) configurado(s)");

        var acceptTask = AcceptClientsAsync();
        var scheduleTask = RunSchedulesAsync();
        await ShowTuiAsync();

        _cts.Cancel();
        _tray.Dispose();
        _listener?.Stop();
        CloseAllClients();
        AddLog("[red]Servidor detenido[/]");
    }

    private static string[] GetLocalIPv4Addresses()
    {
        try
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            return host.AddressList
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.ToString())
                .ToArray();
        }
        catch
        {
            return ["127.0.0.1"];
        }
    }

    private async Task AcceptClientsAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            var listener = _listener;
            if (listener == null)
            {
                await Task.Delay(100);
                continue;
            }

            TcpClient tcpClient;
            try
            {
                tcpClient = await listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                // El listener se detuvo (p. ej. al recargar la configuración); seguir
                // esperando el nuevo listener en lugar de matar el loop de aceptación.
                await Task.Delay(100);
                continue;
            }
            catch (SocketException)
            {
                if (_cts.IsCancellationRequested) break;
                await Task.Delay(100);
                continue;
            }

            _ = HandleClientAsync(tcpClient);
        }
    }

    private async Task HandleClientAsync(TcpClient tcpClient)
    {
        var remoteEp = tcpClient.Client.RemoteEndPoint as IPEndPoint;
        var ip = remoteEp?.Address.ToString() ?? "?";

        using (tcpClient)
        using (var reader = new StreamReader(tcpClient.GetStream()))
        using (var writer = new StreamWriter(tcpClient.GetStream()) { AutoFlush = true })
        {
            string? registerLine;
            try
            {
                using var registerCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                registerCts.CancelAfter(TimeSpan.FromSeconds(5));
                registerLine = await reader.ReadLineAsync(registerCts.Token);
            }
            catch { return; }

            if (registerLine == null || !registerLine.StartsWith(Protocol.RegisterPrefix))
                return;

            var (token, clientId) = Protocol.ParseRegister(registerLine);
            if (clientId == null)
            {
                await writer.WriteLineAsync($"{Protocol.ErrorPrefix}:Registro inválido");
                return;
            }

            // Validación de token (si está definido en server-config.json).
            if (!string.IsNullOrEmpty(_config.AuthToken) && token != _config.AuthToken)
            {
                AddLog($"[red]Conexión rechazada[/]: token inválido desde [yellow]{ip}[/]");
                await writer.WriteLineAsync($"{Protocol.ErrorPrefix}:Token inválido");
                return;
            }

            // Validación de IP permitida (si se configuró allow-list).
            if (_config.AllowedIps.Count > 0 && !_config.AllowedIps.Contains(ip))
            {
                AddLog($"[red]Conexión rechazada[/]: IP [yellow]{ip}[/] no permitida");
                await writer.WriteLineAsync($"{Protocol.ErrorPrefix}:IP no permitida");
                return;
            }

            var mapping = _config.Clients.Find(c => c.Id == clientId);

            if (mapping == null)
            {
                await writer.WriteLineAsync($"{Protocol.ErrorPrefix}:Cliente no configurado");
                return;
            }

            var state = new ClientState
            {
                Id = clientId,
                Ip = ip,
                AudioFile = mapping.AudioFile,
                Status = "[green]Conectado[/]",
                LastTrigger = "—",
                Connection = tcpClient
            };

            // Si el mismo ID ya tenía una conexión activa, cerrarla para que no siga
            // disparando con el mapeo viejo ni pise el estado de esta nueva conexión.
            _clients.TryGetValue(clientId, out var previous);
            _clients[clientId] = state;
            if (previous != null && !ReferenceEquals(previous, state))
            {
                try { previous.Connection?.Close(); } catch { }
            }

            try
            {
                AddLog($"Cliente '[yellow]{Markup.Escape(clientId)}[/]' conectado desde [cyan]{ip}[/]");
                await writer.WriteLineAsync($"{Protocol.OkPrefix}:{Path.GetFileName(mapping.AudioFile)}");

                while (!_cts.IsCancellationRequested)
                {
                    string? line;
                    try { line = await reader.ReadLineAsync(); }
                    catch { break; }

                    if (line == null) break;

                    if (line == Protocol.TriggerCommand)
                    {
                        _ = PlayAudioAsync(mapping, clientId, writer);
                    }
                    else if (line == Protocol.ByeCommand)
                    {
                        break;
                    }
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                // Solo remover si este handler sigue siendo dueño del estado del cliente.
                if (((ICollection<KeyValuePair<string, ClientState>>)_clients).Remove(new(clientId, state)))
                    AddLog($"Cliente '[yellow]{Markup.Escape(clientId)}[/]' [red]desconectado[/]");
            }
        }
    }

    private void CloseAllClients()
    {
        foreach (var state in _clients.Values)
        {
            try { state.Connection?.Close(); } catch { }
        }
        _clients.Clear();
    }

    private void RestartListener()
    {
        try
        {
            _listener?.Stop();
            var newListener = new TcpListener(IPAddress.Any, _config.Port);
            newListener.Start();
            _listener = newListener;
        }
        catch (Exception ex)
        {
            AddLog($"[red]Error[/] reiniciando servidor en puerto {_config.Port}: {Markup.Escape(ex.Message)}");
        }
    }

    private async Task PlayAudioAsync(ClientMapping mapping, string clientId, StreamWriter writer)
    {
        if (_clients.TryGetValue(clientId, out var state))
        {
            state.Status = "[yellow]⏳ En cola[/]";
            state.LastTrigger = DateTime.Now.ToString("HH:mm:ss");
        }

        var audioName = Path.GetFileName(mapping.AudioFile);
        var fullPath = _config.GetFullAudioPath(mapping);

        try
        {
            await _audioGate.WaitAsync(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (!File.Exists(fullPath))
            {
                AddLog($"[red]Error[/]: archivo no encontrado [yellow]{Markup.Escape(fullPath)}[/]");
                try
                {
                    await writer.WriteLineAsync($"{Protocol.ErrorPrefix}:Archivo de audio no encontrado");
                }
                catch { /* si el cliente ya se desconectó, el log ya registró el error */ }
                return;
            }

            if (_clients.TryGetValue(clientId, out state))
            {
                state.Status = "[yellow]▶ Reproduciendo[/]";
            }

            AddLog($"'{Markup.Escape(clientId)}' [yellow]▶[/] [cyan]{Markup.Escape(audioName)}[/]");
            await writer.WriteLineAsync(Protocol.OkPrefix);

            // Silencia/reduce las demás aplicaciones de Windows mientras se reproduce el audio
            using (SystemAudioDucker.DuckOtherApplications())
            {
                using var reader = new AudioFileReader(fullPath);
                using var waveOut = new WaveOutEvent();
                waveOut.Init(reader);
                waveOut.Play();

                while (waveOut.PlaybackState == PlaybackState.Playing && !_cts.IsCancellationRequested)
                {
                    await Task.Delay(50);
                }
            }
        }
        catch (Exception ex)
        {
            AddLog($"[red]Error[/] reproduciendo '{Markup.Escape(audioName)}': {Markup.Escape(ex.Message)}");
        }
        finally
        {
            if (_clients.TryGetValue(clientId, out var s)
                && (s.Status == "[yellow]▶ Reproduciendo[/]" || s.Status == "[yellow]⏳ En cola[/]"))
            {
                s.Status = "[green]Conectado[/]";
            }
            _audioGate.Release();
        }
    }

    private async Task RunSchedulesAsync()
    {
        // Las programaciones ya habilitadas empiezan a contar desde el arranque:
        // esperan su intervalo en vez de dispararse todas de golpe al iniciar.
        var startedAt = DateTime.Now;
        lock (_configLock)
        {
            foreach (var s in _config.Schedules.Where(s => s.Enabled))
                _lastSchedulePlay[s.Id] = startedAt;
        }

        while (!_cts.IsCancellationRequested)
        {
            var now = DateTime.Now;

            // Snapshot bajo lock: el editor puede modificar _config.Schedules en otro hilo.
            List<AudioSchedule> enabledSchedules;
            lock (_configLock)
            {
                enabledSchedules = _config.Schedules.Where(s => s.Enabled).ToList();
            }

            foreach (var s in enabledSchedules)
            {
                var lastPlay = _lastSchedulePlay.GetValueOrDefault(s.Id, DateTime.MinValue);
                var nextRun = ServerConfig.GetNextScheduleRun(s, now, lastPlay);

                if (nextRun is DateTime next && next <= now)
                {
                    _lastSchedulePlay[s.Id] = now;
                    _ = PlayScheduledAudioAsync(s);
                }
            }
            await Task.Delay(1000);
        }
    }

    private async Task PlayScheduledAudioAsync(AudioSchedule schedule)
    {
        var audioName = Path.GetFileName(schedule.AudioFile);
        var fullPath = _config.GetFullAudioPathByName(schedule.AudioFile);

        if (!File.Exists(fullPath))
        {
            AddLog($"[red]Error[/] '{Markup.Escape(schedule.Description)}': archivo no encontrado [yellow]{Markup.Escape(fullPath)}[/]");
            lock (_configLock) { schedule.Enabled = false; }
            return;
        }

        try
        {
            await _audioGate.WaitAsync(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            AddLog($"⏰ [cyan]{Markup.Escape(schedule.Description)}[/]");

            using (SystemAudioDucker.DuckOtherApplications())
            {
                using var reader = new AudioFileReader(fullPath);
                using var waveOut = new WaveOutEvent();
                waveOut.Init(reader);
                waveOut.Play();

                while (waveOut.PlaybackState == PlaybackState.Playing && !_cts.IsCancellationRequested)
                {
                    await Task.Delay(50);
                }
            }
        }
        catch (Exception ex)
        {
            var msg = ex.Message.Split('\n')[0].Trim();
            AddLog($"[red]Error[/] '{Markup.Escape(schedule.Description)}': {Markup.Escape(msg)}");
            lock (_configLock) { schedule.Enabled = false; }
        }
        finally
        {
            _audioGate.Release();
        }
    }

    private void AddLog(string message)
    {
        var entry = $"[dim]{DateTime.Now:HH:mm:ss}[/] {message}";
        lock (_logLock)
        {
            _logEntries.Add(entry);
            if (_logEntries.Count > 100)
                _logEntries.RemoveAt(0);
        }
        LogFile.Append(LogFile.StripMarkup($"{DateTime.Now:HH:mm:ss} {message}"));
    }

    private async Task ShowTuiAsync()
    {
        AnsiConsole.Clear();

        while (!_cts.IsCancellationRequested)
        {
            await AnsiConsole.Live(BuildLayout())
                .AutoClear(false)
                .StartAsync(async ctx =>
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        try
                        {
                            if (Console.KeyAvailable)
                            {
                                var key = Console.ReadKey(true);
                                if (key.Key == ConsoleKey.Escape)
                                {
                                    _cts.Cancel();
                                    break;
                                }
                                if (key.Key == ConsoleKey.C)
                                {
                                    break;
                                }
                            }
                        }
                        catch (InvalidOperationException) { }

                        // Si la consola está oculta en la bandeja, no intentar redibujar (evita errores).
                        if (_tray != null && !_tray.IsConsoleVisible)
                        {
                            await Task.Delay(200);
                            continue;
                        }

                        ctx.UpdateTarget(BuildLayout());
                        ctx.Refresh();
                        await Task.Delay(200);
                    }
                });

            if (_cts.IsCancellationRequested) break;

            await ShowConfigEditorAsync();
            CloseAllClients();
            AddLog("[yellow]Configuración actualizada[/]");
            RestartListener();
        }
    }

    private async Task ShowConfigEditorAsync()
    {
        var choices = new[] { "Agregar cliente", "Editar cliente", "Eliminar cliente", "Agregar programación", "Editar programación", "Eliminar programación", "Cambiar carpeta de audios", "Cambiar puerto", "Cambiar token de acceso", "Cambiar IPs permitidas", "Cambiar modo de inicio (Servidor/Cliente)", "Guardar y volver", "Salir sin guardar" };

        while (true)
        {
            AnsiConsole.Clear();
            var choice = AnsiConsole.Prompt(
                new SelectionPrompt<string>()
                    .Title("[bold cyan]Configuración del Servidor[/]")
                    .PageSize(10)
                    .AddChoices(choices));

            switch (choice)
            {
                case "Agregar cliente":
                    await AddClientAsync();
                    break;
                case "Editar cliente":
                    await EditClientAsync();
                    break;
                case "Eliminar cliente":
                    await DeleteClientAsync();
                    break;
                case "Agregar programación":
                    await AddScheduleAsync();
                    break;
                case "Editar programación":
                    await EditScheduleAsync();
                    break;
                case "Eliminar programación":
                    await DeleteScheduleAsync();
                    break;
                case "Cambiar carpeta de audios":
                    await ChangeAudioFolderAsync();
                    break;
                case "Cambiar puerto":
                    await ChangePortAsync();
                    break;
                case "Cambiar token de acceso":
                    await ChangeAuthTokenAsync();
                    break;
                case "Cambiar IPs permitidas":
                    await ChangeAllowedIpsAsync();
                    break;
                case "Cambiar modo de inicio (Servidor/Cliente)":
                    await ChangeStartModeAsync();
                    break;
                case "Guardar y volver":
                    await SaveConfigAsync();
                    return;
                case "Salir sin guardar":
                    return;
            }
        }
    }

    private async Task AddClientAsync()
    {
        var id = InputPrompt.AskNonEmpty("[bold]ID del cliente[/] (ej: PC16):");
        if (_config.Clients.Any(c => c.Id == id))
        {
            AnsiConsole.MarkupLine("[red]Ya existe un cliente con ese ID[/]");
            await WaitForKeyAsync();
            return;
        }

        var audioFile = PromptAudioFile("Archivo de audio del cliente");
        if (audioFile == null) return;
        var description = AnsiConsole.Ask<string>("[bold]Descripción[/] (opcional):", "");

        _config.Clients.Add(new ClientMapping
        {
            Id = id,
            AudioFile = audioFile,
            Description = description
        });

        AnsiConsole.MarkupLine($"[green]✓ Cliente '{Markup.Escape(id)}' agregado[/]");
        WarnIfAudioMissing(audioFile);
        await WaitForKeyAsync();
    }

    private void WarnIfAudioMissing(string audioFile)
    {
        var fullPath = _config.GetFullAudioPathByName(audioFile);
        if (File.Exists(fullPath)) return;
        AnsiConsole.MarkupLine($"[yellow]⚠ No se encontró el archivo de audio[/]: [cyan]{Markup.Escape(fullPath)}[/]");
    }

    // Selector de audio: lista los archivos de la carpeta configurada (con búsqueda
    // escribiendo), permite escribir un nombre/ruta manual o cancelar.
    private string? PromptAudioFile(string title, string? currentAudio = null)
    {
        var usingCurrentDirectory = string.IsNullOrWhiteSpace(_config.AudioFolder);
        var folder = usingCurrentDirectory ? Directory.GetCurrentDirectory() : _config.AudioFolder!;
        var files = new List<string>();

        try
        {
            if (Directory.Exists(folder))
            {
                files = Directory.EnumerateFiles(folder)
                    .Where(f => AudioExtensions.Contains(Path.GetExtension(f)))
                    .Select(f => Path.GetFileName(f))
                    .Where(n => !string.IsNullOrEmpty(n))
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            else
            {
                AnsiConsole.MarkupLine($"[yellow]⚠ No se encontró la carpeta de audios[/]: [cyan]{Markup.Escape(folder)}[/]");
                AnsiConsole.MarkupLine("[yellow]Configúrela con 'Cambiar carpeta de audios' o escriba el nombre manualmente.[/]");
            }
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[yellow]⚠ No se pudo leer la carpeta de audios[/]: {Markup.Escape(ex.Message)}");
        }

        if (usingCurrentDirectory)
            AnsiConsole.MarkupLine("[dim]Sin carpeta de audios configurada: se listan los audios de la carpeta actual.[/]");

        var options = new List<AudioOption>();
        if (!string.IsNullOrWhiteSpace(currentAudio))
        {
            var exists = File.Exists(_config.GetFullAudioPathByName(currentAudio));
            var marker = exists ? " [green](actual)[/]" : " [yellow](actual, no encontrado)[/]";
            options.Add(new AudioOption(currentAudio, Markup.Escape(Path.GetFileName(currentAudio)) + marker));
        }

        foreach (var file in files)
        {
            if (!string.IsNullOrWhiteSpace(currentAudio)
                && string.Equals(file, currentAudio, StringComparison.OrdinalIgnoreCase))
                continue;
            options.Add(new AudioOption(file, Markup.Escape(file)));
        }

        options.Add(new AudioOption(ManualAudioOption, "[cyan]✏ Escribir nombre/ruta manualmente...[/]"));
        options.Add(new AudioOption(CancelAudioOption, "[red]Cancelar[/]"));

        var folderLabel = usingCurrentDirectory ? "carpeta actual" : folder;
        var countNote = files.Count == 0 ? "sin archivos de audio" : $"{files.Count} audio(s)";
        var header = $"[bold]{Markup.Escape(title)}[/] [dim]({countNote} en {Markup.Escape(folderLabel)})[/]";

        var selected = AnsiConsole.Prompt(
            new SelectionPrompt<AudioOption>()
                .Title(header)
                .PageSize(12)
                .EnableSearch()
                .SearchPlaceholderText("[grey]Escriba para filtrar...[/]")
                .MoreChoicesText("[grey](Use flechas o escriba para filtrar)[/]")
                .UseConverter(o => o.Label)
                .AddChoices(options));

        if (selected.Value == CancelAudioOption) return null;

        if (selected.Value == ManualAudioOption)
        {
            var prompt = usingCurrentDirectory
                ? "[bold]Nombre o ruta del archivo de audio[/]:"
                : $"[bold]Nombre del archivo de audio[/] (en {Markup.Escape(folder)}):";
            return InputPrompt.AskNonEmpty(prompt, currentAudio ?? "");
        }

        return selected.Value;
    }

    private static string PromptIntervalUnit(string? current = null)
    {
        var options = new List<string> { "segundos", "minutos", "horas" };
        var title = "[bold]Unidad de tiempo[/]";
        if (!string.IsNullOrEmpty(current))
        {
            var normalized = options.Contains(current) ? current : "minutos";
            options.Remove(normalized);
            options.Insert(0, normalized);
            title += $" (actual: {normalized})";
        }
        return AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title(title)
                .AddChoices(options));
    }

    private async Task EditClientAsync()
    {
        if (_config.Clients.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]No hay clientes configurados[/]");
            await WaitForKeyAsync();
            return;
        }

        var ids = _config.Clients.Select(c => Markup.Escape($"{c.Id} — {c.Description} ({Path.GetFileName(c.AudioFile)})")).ToList();
        ids.Add("Cancelar");
        var selected = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title("[bold]Seleccione cliente a editar[/]")
                .PageSize(10)
                .AddChoices(ids));

        if (selected == "Cancelar") return;

        var index = ids.IndexOf(selected);
        var client = _config.Clients[index];

        var newAudio = PromptAudioFile($"Archivo de audio para '{client.Id}'", client.AudioFile);
        if (newAudio == null) return;
        var newDesc = AnsiConsole.Ask<string>($"[bold]Descripción[/] ({Markup.Escape(client.Description)}):", client.Description);

        _config.Clients[index] = client with { AudioFile = newAudio, Description = newDesc };
        AnsiConsole.MarkupLine($"[green]✓ Cliente '{Markup.Escape(client.Id)}' actualizado[/]");
        WarnIfAudioMissing(newAudio);
        await WaitForKeyAsync();
    }

    private async Task DeleteClientAsync()
    {
        if (_config.Clients.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]No hay clientes para eliminar[/]");
            await WaitForKeyAsync();
            return;
        }

        var ids = _config.Clients.Select(c => Markup.Escape($"{c.Id} — {c.Description}")).ToList();
        ids.Add("Cancelar");
        var selected = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title("[bold]Seleccione cliente a eliminar[/]")
                .PageSize(10)
                .AddChoices(ids));

        if (selected == "Cancelar") return;

        var index = ids.IndexOf(selected);
        var client = _config.Clients[index];

        if (AnsiConsole.Confirm($"¿Eliminar cliente '{Markup.Escape(client.Id)}'?"))
        {
            _config.Clients.RemoveAt(index);
            AnsiConsole.MarkupLine($"[red]✓ Cliente '{Markup.Escape(client.Id)}' eliminado[/]");
        }
        await WaitForKeyAsync();
    }

    private async Task ChangeAudioFolderAsync()
    {
        var current = string.IsNullOrEmpty(_config.AudioFolder) ? "(sin carpeta base)" : Markup.Escape(_config.AudioFolder);
        var folder = AnsiConsole.Ask<string>($"[bold]Ruta de la carpeta de audios[/] ({current}):", _config.AudioFolder ?? "");
        _config.AudioFolder = string.IsNullOrWhiteSpace(folder) ? null : folder;
        AnsiConsole.MarkupLine($"[green]✓ Carpeta de audios cambiada a '{Markup.Escape(_config.AudioFolder ?? "(sin carpeta)")}'[/]");
        await WaitForKeyAsync();
    }

    private async Task ChangePortAsync()
    {
        var port = InputPrompt.AskPort("[bold]Puerto[/] (1-65535):", _config.Port);
        _config.Port = port;
        AnsiConsole.MarkupLine($"[green]✓ Puerto cambiado a {port}[/]");
        await WaitForKeyAsync();
    }

    private async Task ChangeAuthTokenAsync()
    {
        // Si ya hay un token configurado, ofrecer cambiar o desactivar de forma explícita
        // (para que el usuario pueda vaciarlo sin tocar el JSON).
        if (!string.IsNullOrEmpty(_config.AuthToken))
        {
            var action = AnsiConsole.Prompt(
                new SelectionPrompt<string>()
                    .Title($"[bold]Token actual: [yellow]{Markup.Escape(_config.AuthToken)}[/][/]")
                    .AddChoices("Cambiar token", "Desactivar autenticación (vaciar token)", "Cancelar"));

            if (action == "Cancelar") return;

            if (action.StartsWith("Desactivar"))
            {
                _config.AuthToken = "";
                AnsiConsole.MarkupLine("[yellow]Auth desactivada (token vacío)[/]");
                await WaitForKeyAsync();
                return;
            }
        }

        var token = AnsiConsole.Ask<string>("[bold]Nuevo token de acceso[/] (Enter sin valor = cancelar):");
        if (token.Length == 0)
        {
            AnsiConsole.MarkupLine("[yellow]Acción cancelada, token sin cambios[/]");
            await WaitForKeyAsync();
            return;
        }

        _config.AuthToken = token;
        AnsiConsole.MarkupLine("[green]✓ Token de acceso actualizado[/]");
        await WaitForKeyAsync();
    }

    private async Task ChangeAllowedIpsAsync()
    {
        // Si no hay IPs configuradas, el valor por defecto DEBE ser vacío para que
        // apretar Enter mantenga "permitir todas" (antes se guardaba el texto de ayuda).
        var current = string.Join(", ", _config.AllowedIps);
        var input = AnsiConsole.Ask<string>("[bold]IPs permitidas[/] (separadas por coma, vacío = permitir todas):", current);
        _config.AllowedIps = input.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        AnsiConsole.MarkupLine(_config.AllowedIps.Count == 0
            ? "[yellow]Se permiten todas las IPs[/]"
            : $"[green]✓ IPs permitidas actualizadas[/]");
        await WaitForKeyAsync();
    }

private async Task ChangeStartModeAsync()
    {
        var currentMode = AppSettings.GetMode(_settingsPath);
        var currentLabel = currentMode == "client" ? "Cliente" : "Servidor";

        var action = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title($"[bold]Modo de inicio actual: [cyan]{currentLabel}[/][/]")
                .AddChoices("Cambiar a Servidor", "Cambiar a Cliente", "Cancelar"));

        if (action == "Cancelar") return;

        var newMode = action == "Cambiar a Servidor" ? "server" : "client";
        AppSettings.SaveMode(_settingsPath, newMode);

        var newLabel = action == "Cambiar a Servidor" ? "Servidor" : "Cliente";
        AnsiConsole.MarkupLine($"[green]✓ Modo de inicio cambiado a [cyan]{newLabel}[/][/]");
        AnsiConsole.MarkupLine("[yellow]Reinicie ListenerSound para aplicar el cambio.[/]");
        await WaitForKeyAsync();
    }
    private async Task AddScheduleAsync()
    {
        var id = InputPrompt.AskNonEmpty("[bold]ID de la programación[/] (ej: S1):");
        if (_config.Schedules.Any(s => s.Id == id))
        {
            AnsiConsole.MarkupLine("[red]Ya existe una programación con ese ID[/]");
            await WaitForKeyAsync();
            return;
        }

        var audioFile = PromptAudioFile("Archivo de audio de la programación");
        if (audioFile == null) return;
        var description = AnsiConsole.Ask<string>("[bold]Descripción[/]:");
        var repeat = AnsiConsole.Confirm(
            "[bold]¿Repetir cada cierto tiempo?[/] (No = una sola vez al día)", true);
        var intervalValue = 5;
        var intervalUnit = "minutos";
        var dailyTime = "08:00";
        if (repeat)
        {
            intervalValue = InputPrompt.AskPositiveInt("[bold]Intervalo[/] (cada cuánto):", 5);
            intervalUnit = PromptIntervalUnit();
        }
        else
        {
            dailyTime = InputPrompt.AskTimeOfDay("[bold]Hora de reproducción diaria (HH:mm)[/]:", dailyTime);
        }

        lock (_configLock)
        {
            _config.Schedules.Add(new AudioSchedule
            {
                Id = id,
                AudioFile = audioFile,
                Description = description,
                IntervalValue = intervalValue,
                IntervalUnit = intervalUnit,
                Repeat = repeat,
                DailyTime = dailyTime,
                Enabled = true
            });
            _lastSchedulePlay[id] = DateTime.Now;
        }

        AnsiConsole.MarkupLine($"[green]✓ Programación '{Markup.Escape(id)}' agregada[/]");
        WarnIfAudioMissing(audioFile);
        await WaitForKeyAsync();
    }

    private async Task EditScheduleAsync()
    {
        if (_config.Schedules.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]No hay programaciones configuradas[/]");
            await WaitForKeyAsync();
            return;
        }

        var list = _config.Schedules.Select(s =>
        {
            var frequency = s.Repeat
                ? $"cada {s.IntervalValue} {s.IntervalUnit}"
                : $"diario {ServerConfig.FormatDailyTime(s)}";
            return Markup.Escape($"{s.Id} — {s.Description} ({frequency}) — {(s.Enabled ? "Activa" : "Inactiva")}");
        }).ToList();
        list.Add("Cancelar");
        var selected = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title("[bold]Seleccione programación a editar[/]")
                .PageSize(10)
                .AddChoices(list));

        if (selected == "Cancelar") return;

        var index = list.IndexOf(selected);
        var sched = _config.Schedules[index];

        var newAudio = PromptAudioFile($"Archivo de audio para programación '{sched.Id}'", sched.AudioFile);
        if (newAudio == null) return;
        var newDesc = AnsiConsole.Ask<string>($"[bold]Descripción[/] ({Markup.Escape(sched.Description)}):", sched.Description);
        var repeat = AnsiConsole.Confirm(
            $"[bold]¿Repetir cada cierto tiempo?[/] (actual: {(sched.Repeat ? "Sí" : "No, una vez al día")})", sched.Repeat);
        var newInterval = sched.IntervalValue;
        var newUnit = sched.IntervalUnit;
        var currentDaily = ServerConfig.FormatDailyTime(sched);
        var newDailyTime = currentDaily;
        if (repeat)
        {
            newInterval = InputPrompt.AskPositiveInt($"[bold]Intervalo[/] ({sched.IntervalValue}):", sched.IntervalValue);
            newUnit = PromptIntervalUnit(sched.IntervalUnit);
        }
        else
        {
            newDailyTime = InputPrompt.AskTimeOfDay(
                $"[bold]Hora de reproducción diaria (HH:mm)[/] (actual: {currentDaily}):", currentDaily);
        }
        var enabled = AnsiConsole.Confirm(
            $"¿Programación activa? (actual: {(sched.Enabled ? "Sí" : "No")})", sched.Enabled);

        var timingChanged = sched.Repeat != repeat
            || (!repeat && !string.Equals(currentDaily, newDailyTime, StringComparison.Ordinal));

        lock (_configLock)
        {
            _config.Schedules[index] = new AudioSchedule
            {
                Id = sched.Id,
                AudioFile = newAudio,
                Description = newDesc,
                IntervalValue = newInterval,
                IntervalUnit = newUnit,
                Repeat = repeat,
                DailyTime = newDailyTime,
                Enabled = enabled
            };
            if ((!sched.Enabled && enabled) || (enabled && timingChanged))
                _lastSchedulePlay[sched.Id] = DateTime.Now;
        }

        AnsiConsole.MarkupLine($"[green]✓ Programación '{Markup.Escape(sched.Id)}' actualizada[/]");
        WarnIfAudioMissing(newAudio);
        await WaitForKeyAsync();
    }

    private async Task DeleteScheduleAsync()
    {
        if (_config.Schedules.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]No hay programaciones para eliminar[/]");
            await WaitForKeyAsync();
            return;
        }

        var list = _config.Schedules.Select(s => Markup.Escape($"{s.Id} — {s.Description}")).ToList();
        list.Add("Cancelar");
        var selected = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title("[bold]Seleccione programación a eliminar[/]")
                .PageSize(10)
                .AddChoices(list));

        if (selected == "Cancelar") return;

        var index = list.IndexOf(selected);
        var sched = _config.Schedules[index];

        if (AnsiConsole.Confirm($"¿Eliminar programación '{Markup.Escape(sched.Id)}'?"))
        {
            lock (_configLock) { _config.Schedules.RemoveAt(index); }
            _lastSchedulePlay.TryRemove(sched.Id, out _);
            AnsiConsole.MarkupLine($"[red]✓ Programación '{Markup.Escape(sched.Id)}' eliminada[/]");
        }
        await WaitForKeyAsync();
    }

    private async Task SaveConfigAsync()
    {
        string json;
        lock (_configLock)
        {
            json = System.Text.Json.JsonSerializer.Serialize(_config, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        }
        AtomicFile.WriteAllText(_configPath, json);
        AnsiConsole.MarkupLine("[green]✓ Configuración guardada[/]");
        await Task.Delay(500);
    }

    private static async Task WaitForKeyAsync()
    {
        AnsiConsole.Markup("\n[dim]Presione cualquier tecla para continuar...[/]");
        while (!Console.KeyAvailable) await Task.Delay(50);
        Console.ReadKey(true);
    }

    private Table BuildClientTable()
    {
        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("ID")
            .AddColumn("IP")
            .AddColumn("Estado")
            .AddColumn("Audio")
            .AddColumn("Último Disparo");

        foreach (var mapping in _config.Clients)
        {
            _clients.TryGetValue(mapping.Id, out var state);
            var ip = Markup.Escape(state?.Ip ?? "—");
            var status = state?.Status ?? "[red]Desconectado[/]";
            var lastTrigger = Markup.Escape(state?.LastTrigger ?? "—");
            var audioName = Markup.Escape(Path.GetFileName(mapping.AudioFile));

            table.AddRow(Markup.Escape(mapping.Id), ip, status, audioName, lastTrigger);
        }

        return table;
    }

    private Panel BuildLogPanel()
    {
        string logText;
        lock (_logLock)
        {
            logText = string.Join("\n", _logEntries.TakeLast(5));
        }

        return new Panel(new Markup(logText))
        {
            Header = new PanelHeader("Log"),
            Border = BoxBorder.Rounded,
            Expand = true,
        };
    }

    private Panel? BuildSchedulePanel()
    {
        List<AudioSchedule> schedules;
        lock (_configLock)
        {
            schedules = [.. _config.Schedules];
        }

        if (schedules.Count == 0) return null;

        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Audio")
            .AddColumn("Frecuencia")
            .AddColumn("Próximo")
            .AddColumn("Estado");

        var now = DateTime.Now;
        foreach (var s in schedules)
        {
            var lastPlay = _lastSchedulePlay.GetValueOrDefault(s.Id, DateTime.MinValue);
            var next = ServerConfig.GetNextScheduleRun(s, now, lastPlay);
            var nextText = next == null
                ? "[red]—[/]"
                : next.Value <= now
                    ? "[yellow]Ya[/]"
                    : next.Value.Date == now.Date
                        ? next.Value.ToString("HH:mm:ss")
                        : next.Value.ToString("dd/MM HH:mm");
            var status = s.Enabled ? "[green]Activo[/]" : "[red]Inactivo[/]";
            var audioName = Markup.Escape(Path.GetFileName(s.AudioFile));
            var frequencyText = s.Repeat
                ? $"Cada {s.IntervalValue} {Markup.Escape(s.IntervalUnit)}"
                : $"Diario {ServerConfig.FormatDailyTime(s)}";

            table.AddRow(audioName, frequencyText, nextText, status);
        }

        return new Panel(table)
        {
            Header = new PanelHeader("Programación"),
            Border = BoxBorder.Rounded,
            Expand = true,
        };
    }

    private Rows BuildLayout()
    {
        var items = new List<IRenderable>
        {
            new FigletText("ListenerSound") { Color = Color.Aqua }.Centered(),
            new Rule(),
            new Columns(BuildClientTable(), BuildLogPanel()),
        };

        var schedPanel = BuildSchedulePanel();
        if (schedPanel != null)
        {
            items.Add(new Rule());
            items.Add(schedPanel);
        }

        items.Add(new Rule());
        items.Add(new Markup("[dim]C = Config  |  ESC = Salir\nMinimizar o cerrar oculta la ventana a la bandeja. Doble clic en el icono para volver.[/]").Centered());

        return new Rows([.. items]);
    }
}

public class ClientState
{
    public string Id { get; set; } = "";
    public string Ip { get; set; } = "";
    public string AudioFile { get; set; } = "";
    public string Status { get; set; } = "";
    public string LastTrigger { get; set; } = "";
    internal TcpClient? Connection { get; set; }
}
