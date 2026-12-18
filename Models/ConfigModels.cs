using System.Globalization;
using System.Text.Json;

namespace ListenerSound.Models;

public record ClientMapping
{
    public string Id { get; set; } = "";
    public string AudioFile { get; set; } = "";
    public string Description { get; set; } = "";
}

public class AudioSchedule
{
    public string Id { get; set; } = "";
    public string AudioFile { get; set; } = "";
    public string Description { get; set; } = "";
    public int IntervalValue { get; set; } = 5;
    public string IntervalUnit { get; set; } = "minutos";
    // Si es true se repite cada IntervalValue/IntervalUnit; si es false se
    // reproduce una sola vez al día a la hora indicada en DailyTime (HH:mm).
    public bool Repeat { get; set; } = true;
    public string DailyTime { get; set; } = "08:00";
    public bool Enabled { get; set; } = true;
}

public class ServerConfig
{
    public int Port { get; set; } = 5000;
    public string AuthToken { get; set; } = "";
    public List<string> AllowedIps { get; set; } = [];
    public string? AudioFolder { get; set; }
    public List<ClientMapping> Clients { get; set; } = [];
    public List<AudioSchedule> Schedules { get; set; } = [];

    public string GetFullAudioPath(ClientMapping mapping)
    {
        var fileName = Path.GetFileName(mapping.AudioFile);
        return string.IsNullOrEmpty(AudioFolder)
            ? mapping.AudioFile
            : Path.Combine(AudioFolder, fileName);
    }

    public string GetFullAudioPathByName(string audioFile)
    {
        var fileName = Path.GetFileName(audioFile);
        return string.IsNullOrEmpty(AudioFolder)
            ? audioFile
            : Path.Combine(AudioFolder, fileName);
    }

    public static TimeSpan GetScheduleInterval(AudioSchedule s) => s.IntervalUnit switch
    {
        "segundos" => TimeSpan.FromSeconds(s.IntervalValue),
        "horas" => TimeSpan.FromHours(s.IntervalValue),
        _ => TimeSpan.FromMinutes(s.IntervalValue)
    };

    public static bool TryParseDailyTime(string? text, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!TimeOnly.TryParseExact(text.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return false;
        time = parsed.ToTimeSpan();
        return true;
    }

    public static TimeSpan GetDailyTime(AudioSchedule s) =>
        TryParseDailyTime(s.DailyTime, out var time) ? time : new TimeSpan(8, 0, 0);

    public static string FormatDailyTime(AudioSchedule s)
    {
        var time = GetDailyTime(s);
        return time.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
    }

    // Próxima fecha/hora en que debe dispararse la programación según su modo:
    // - Repeat = true: última reproducción + intervalo.
    // - Repeat = false: una vez al día a DailyTime (hoy si aún no ocurrió/pasó la
    //   última reproducción; si ya se reprodujo hoy, mañana a esa misma hora).
    // Devuelve null si la programación está deshabilitada.
    public static DateTime? GetNextScheduleRun(AudioSchedule s, DateTime now, DateTime lastPlay)
    {
        if (!s.Enabled) return null;

        if (s.Repeat)
        {
            if (lastPlay == DateTime.MinValue) return DateTime.MinValue;
            try { return lastPlay + GetScheduleInterval(s); }
            catch (ArgumentOutOfRangeException) { return DateTime.MaxValue; }
        }

        var todayTarget = now.Date + GetDailyTime(s);
        return lastPlay < todayTarget ? todayTarget : todayTarget.AddDays(1);
    }
}

public class ClientConfig
{
    public string ServerIp { get; set; } = "127.0.0.1";
    public int ServerPort { get; set; } = 5000;
    public string ClientId { get; set; } = "";
    public string AuthToken { get; set; } = "";
    public string TriggerKey { get; set; } = "F4";
    public string Description { get; set; } = "";
}

public static class ConfigLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static ServerConfig LoadServerConfig(string path = "server-config.json")
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<ServerConfig>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Error cargando {path}");
    }

    public static ClientConfig LoadClientConfig(string path = "client-config.json")
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<ClientConfig>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Error cargando {path}");
    }
}
