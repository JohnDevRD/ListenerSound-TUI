using ListenerSound.Models;
using Spectre.Console;

namespace ListenerSound.Common;

// Validaciones reutilizables para los editores interactivos de la TUI.
public static class InputPrompt
{
    public static int AskPort(string prompt, int current)
    {
        var fallback = current is >= 1 and <= 65535 ? current : 5000;
        while (true)
        {
            var port = AnsiConsole.Ask<int>(prompt, fallback);
            if (port is >= 1 and <= 65535) return port;
            AnsiConsole.MarkupLine("[red]El puerto debe estar entre 1 y 65535.[/]");
        }
    }

    public static int AskPositiveInt(string prompt, int current)
    {
        var fallback = current > 0 ? current : 1;
        while (true)
        {
            var value = AnsiConsole.Ask<int>(prompt, fallback);
            if (value > 0) return value;
            AnsiConsole.MarkupLine("[red]El valor debe ser mayor que 0.[/]");
        }
    }

    public static string AskNonEmpty(string prompt, string current = "")
    {
        while (true)
        {
            var value = AnsiConsole.Ask<string>(prompt, current).Trim();
            if (value.Length > 0) return value;
            AnsiConsole.MarkupLine("[red]El valor no puede estar vacío.[/]");
        }
    }

    public static string AskTimeOfDay(string prompt, string current)
    {
        var fallback = ServerConfig.TryParseDailyTime(current, out var validTime)
            ? validTime.ToString(@"hh\:mm")
            : "08:00";
        while (true)
        {
            var text = AnsiConsole.Ask<string>(prompt, fallback);
            if (ServerConfig.TryParseDailyTime(text, out var time))
                return time.ToString(@"hh\:mm");
            AnsiConsole.MarkupLine("[red]Ingrese una hora válida en formato HH:mm (ej: 08:00 o 18:30).[/]");
        }
    }
}
