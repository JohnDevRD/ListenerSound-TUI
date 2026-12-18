using Spectre.Console;
using ListenerSound.Models;
using ListenerSound.Server;
using ListenerSound.Client;
using ListenerSound.Common;

var isRelaunch = args.Any(a => a.Equals("--relaunch", StringComparison.OrdinalIgnoreCase));
var startHidden = args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));

string? savedMode = null;
if (args.Length == 0)
{
    savedMode = AppSettings.GetMode(GetSettingsPath());
    if (savedMode == "server" || savedMode == "client")
        startHidden = true; // doble clic / inicio automático: arrancar directo en segundo plano
}

if (startHidden) WindowsTray.HideConsoleWindow();
Console.Title = "ListenerSound";

string? mode;

if (args.Length == 0)
{
    if (savedMode == "server" || savedMode == "client")
    {
        // Modo ya guardado desde una ejecución anterior: arrancar en segundo plano sin preguntar.
        mode = savedMode;
    }
    else
    {
        AnsiConsole.Write(new FigletText("ListenerSound").Color(Color.Aqua).Centered());
        var choice = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title("[bold]Seleccione el modo de inicio:[/]")
                .AddChoices("Servidor", "Cliente", "Salir"));

        mode = choice switch
        {
            "Servidor" => "server",
            "Cliente"  => "client",
            _          => null
        };

        if (mode == null) return;

        // Persistir el modo elegido para los próximos arranques.
        AppSettings.SaveMode(GetSettingsPath(), mode);
        AnsiConsole.MarkupLine($"[yellow]Modo guardado: [cyan]{choice}[/] (se abrirá directo la próxima vez).[/]");
        await Task.Delay(800);
    }
}
else
{
    mode = args[0].ToLowerInvariant();
}

// Una sola instancia por modo. Si ya hay una ejecutándose, se le pide que
// muestre su ventana en lugar de iniciar un proceso duplicado.
using var instanceMutex = mode is "server" or "client" ? AcquireInstance(mode, isRelaunch) : null;
if (mode is "server" or "client" && instanceMutex == null) return;

if (mode == "server")
{
    var configPath = EnsureServerConfig();
    var settingsPath = GetSettingsPath();
    try
    {
        var config = ConfigLoader.LoadServerConfig(configPath);
        var server = new ServerApp(config, configPath, settingsPath, startHidden);
        await server.RunAsync();
    }
    catch (Exception ex)
    {
        AnsiConsole.MarkupLine($"[red]Error:[/] {Markup.Escape(ex.Message)}");
    }
}
else if (mode == "client")
{
    var configPath = EnsureClientConfig();
    var settingsPath = GetSettingsPath();
    try
    {
        var config = ConfigLoader.LoadClientConfig(configPath);
        var client = new ClientApp(config, configPath, settingsPath, startHidden);
        await client.RunAsync();
    }
    catch (Exception ex)
    {
        AnsiConsole.MarkupLine($"[red]Error:[/] {Markup.Escape(ex.Message)}");
    }
}
else
{
    AnsiConsole.MarkupLine($"[red]Error:[/] Modo desconocido '[yellow]{Markup.Escape(mode)}[/]'. Use [cyan]server[/] o [cyan]client[/].");
}

// Ruta del archivo de ajustes de la aplicación. Se fija SIEMPRE en la carpeta del
// ejecutable (AppContext.BaseDirectory) para que leer y guardar sean consistentes,
// sin importar desde dónde se lance la app (dotnet run, doble clic u otra terminal).
// Si aún existe un app-settings.json en el directorio de trabajo (versiones anteriores),
// se migra automáticamente a la carpeta del exe.
static string GetSettingsPath()
{
    var exePath = Path.Combine(AppContext.BaseDirectory, "app-settings.json");
    if (File.Exists(exePath)) return exePath;

    var legacy = Path.Combine(Directory.GetCurrentDirectory(), "app-settings.json");
    if (File.Exists(legacy))
    {
        try { File.Move(legacy, exePath); return exePath; }
        catch { }
    }

    return exePath;
}

// Garantiza una única instancia por modo y avisa a la existente que muestre su ventana.
// En un relanzamiento por cierre de consola (--relaunch), el proceso anterior todavía
// puede retener el mutex unos milisegundos mientras termina: se espera brevemente.
static Mutex? AcquireInstance(string mode, bool isRelaunch)
{
    var mutex = new Mutex(false, $@"Local\ListenerSound_{mode}");
    try
    {
        bool acquired;
        if (isRelaunch)
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { acquired = true; }
        }
        else
        {
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }

            if (!acquired && OperatingSystem.IsWindows())
            {
                for (var attempt = 0; attempt < 20; attempt++)
                {
                    try
                    {
                        using var showEvent = EventWaitHandle.OpenExisting($@"Local\ListenerSound_Show_{mode}");
                        showEvent.Set();
                        break;
                    }
                    catch
                    {
                        Thread.Sleep(50);
                    }
                }
            }
        }

        if (!acquired)
        {
            mutex.Dispose();
            return null;
        }
        return mutex;
    }
    catch
    {
        mutex.Dispose();
        throw;
    }
}

// Busca el archivo de configuración primero junto al ejecutable (carpeta del exe)
// y, si no existe, en el directorio de trabajo actual. Así el exe autocontenido
// puede ejecutarse con doble clic desde cualquier carpeta.
static string ResolveConfigPath(string fileName)
{
    var exePath = Path.Combine(AppContext.BaseDirectory, fileName);
    if (File.Exists(exePath)) return exePath;
    return Path.Combine(Directory.GetCurrentDirectory(), fileName);
}

// Crea el archivo de configuración con valores por defecto si no existe,
// permitiendo que un usuario no-técnico arranque de inmediato sin crear el JSON a mano.
static string EnsureConfigFile(string fileName, string defaultJson)
{
    var path = ResolveConfigPath(fileName);
    if (File.Exists(path)) return path;

    try
    {
        File.WriteAllText(path, defaultJson);
        AnsiConsole.MarkupLine($"[yellow]Creado [cyan]{Path.GetFileName(path)}[/] con valores por defecto.[/]");
        return path;
    }
    catch (UnauthorizedAccessException) { }
    catch (IOException) { }

    var cwdPath = Path.Combine(Directory.GetCurrentDirectory(), fileName);
    File.WriteAllText(cwdPath, defaultJson);
    AnsiConsole.MarkupLine($"[yellow]Creado [cyan]{fileName}[/] (carpeta actual) con valores por defecto.[/]");
    return cwdPath;
}

static string EnsureServerConfig()
{
    var defaultJson = """
    {
      "Port": 5000,
      "AuthToken": "",
      "AllowedIps": [],
      "AudioFolder": "audio",
      "Clients": [],
      "Schedules": []
    }
    """;
    return EnsureConfigFile("server-config.json", defaultJson);
}

static string EnsureClientConfig()
{
    var defaultJson = """
    {
      "ServerIp": "127.0.0.1",
      "ServerPort": 5000,
      "ClientId": "PC1",
      "AuthToken": "",
      "TriggerKey": "F4",
      "Description": "Cliente de ListenerSound"
    }
    """;
    return EnsureConfigFile("client-config.json", defaultJson);
}
