using ListenerSound.Models;

namespace ListenerSound.Tests;

public class ConfigModelsTests
{
    [Theory]
    [InlineData(5, "segundos", 5)]
    [InlineData(2, "minutos", 120)]
    [InlineData(3, "horas", 10800)]
    [InlineData(4, "unidad-desconocida", 240)]
    public void GetScheduleInterval_MapsUnits(int value, string unit, int expectedSeconds)
    {
        var schedule = new AudioSchedule { IntervalValue = value, IntervalUnit = unit };

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), ServerConfig.GetScheduleInterval(schedule));
    }

    [Fact]
    public void GetFullAudioPath_WithAudioFolder_StripsSubdirectories()
    {
        var config = new ServerConfig { AudioFolder = "audios" };
        var mapping = new ClientMapping { AudioFile = Path.Combine("sub", "clip.wav") };

        Assert.Equal(Path.Combine("audios", "clip.wav"), config.GetFullAudioPath(mapping));
    }

    [Fact]
    public void GetFullAudioPath_WithoutAudioFolder_ReturnsConfiguredValue()
    {
        var config = new ServerConfig { AudioFolder = null };
        var mapping = new ClientMapping { AudioFile = Path.Combine("sub", "clip.wav") };

        Assert.Equal(mapping.AudioFile, config.GetFullAudioPath(mapping));
    }

    [Fact]
    public void GetFullAudioPathByName_WithAudioFolder_StripsSubdirectories()
    {
        var config = new ServerConfig { AudioFolder = "audios" };

        Assert.Equal(Path.Combine("audios", "bell.wav"), config.GetFullAudioPathByName(Path.Combine("sub", "bell.wav")));
    }

    [Theory]
    [InlineData("08:00", 8, 0)]
    [InlineData("8:30", 8, 30)]
    [InlineData(" 23:59 ", 23, 59)]
    public void TryParseDailyTime_Valid(string text, int hours, int minutes)
    {
        Assert.True(ServerConfig.TryParseDailyTime(text, out var time));
        Assert.Equal(new TimeSpan(hours, minutes, 0), time);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("24:00")]
    [InlineData("25:10")]
    [InlineData("12:60")]
    [InlineData("8")]
    [InlineData("abc")]
    public void TryParseDailyTime_Invalid(string? text)
    {
        Assert.False(ServerConfig.TryParseDailyTime(text, out _));
    }

    [Fact]
    public void FormatDailyTime_InvalidFallsBackToDefault()
    {
        var schedule = new AudioSchedule { DailyTime = "abc" };

        Assert.Equal("08:00", ServerConfig.FormatDailyTime(schedule));
    }

    [Fact]
    public void GetNextScheduleRun_Repeat_UsesInterval()
    {
        var schedule = new AudioSchedule
        {
            Enabled = true,
            Repeat = true,
            IntervalValue = 5,
            IntervalUnit = "minutos"
        };
        var lastPlay = new DateTime(2026, 1, 10, 10, 0, 0);

        Assert.Equal(new DateTime(2026, 1, 10, 10, 5, 0), ServerConfig.GetNextScheduleRun(schedule, lastPlay.AddMinutes(4), lastPlay));
        Assert.Equal(lastPlay.AddMinutes(5), ServerConfig.GetNextScheduleRun(schedule, lastPlay.AddMinutes(5), lastPlay));
    }

    [Fact]
    public void GetNextScheduleRun_Daily_WaitsUntilTargetTime()
    {
        var schedule = new AudioSchedule
        {
            Enabled = true,
            Repeat = false,
            DailyTime = "08:00"
        };
        var lastPlay = new DateTime(2026, 1, 9, 8, 0, 0);
        var target = new DateTime(2026, 1, 10, 8, 0, 0);

        Assert.Equal(target, ServerConfig.GetNextScheduleRun(schedule, new DateTime(2026, 1, 10, 7, 59, 0), lastPlay));
        Assert.Equal(target, ServerConfig.GetNextScheduleRun(schedule, target, lastPlay));
    }

    [Fact]
    public void GetNextScheduleRun_Daily_AfterFiredToday_ReturnsTomorrow()
    {
        var schedule = new AudioSchedule
        {
            Enabled = true,
            Repeat = false,
            DailyTime = "08:00"
        };
        var firedAt = new DateTime(2026, 1, 10, 8, 0, 1);
        var tomorrowTarget = new DateTime(2026, 1, 11, 8, 0, 0);

        Assert.Equal(tomorrowTarget, ServerConfig.GetNextScheduleRun(schedule, new DateTime(2026, 1, 10, 12, 0, 0), firedAt));
    }

    [Fact]
    public void GetNextScheduleRun_Daily_StartupAfterTarget_WaitsTomorrow()
    {
        // Al arrancar el servidor después de la hora diaria no debe dispararse
        // de golpe: se inicializa lastPlay con la hora de arranque.
        var schedule = new AudioSchedule
        {
            Enabled = true,
            Repeat = false,
            DailyTime = "08:00"
        };
        var startedAt = new DateTime(2026, 1, 10, 9, 0, 0);
        var tomorrowTarget = new DateTime(2026, 1, 11, 8, 0, 0);

        Assert.Equal(tomorrowTarget, ServerConfig.GetNextScheduleRun(schedule, startedAt, startedAt));
    }

    [Fact]
    public void GetNextScheduleRun_Disabled_ReturnsNull()
    {
        var schedule = new AudioSchedule { Enabled = false };

        Assert.Null(ServerConfig.GetNextScheduleRun(schedule, new DateTime(2026, 1, 10, 10, 0, 0), DateTime.MinValue));
    }

    [Fact]
    public void LoadServerConfig_OldScheduleWithoutRepeat_DefaultsToRepeatTrue()
    {
        var path = Path.Combine(Path.GetTempPath(), $"listenersound-server-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
                {
                  "schedules": [
                    { "id": "S1", "audioFile": "a.wav", "intervalValue": 2, "intervalUnit": "horas", "enabled": true }
                  ]
                }
                """);

            var config = ConfigLoader.LoadServerConfig(path);

            var schedule = Assert.Single(config.Schedules);
            Assert.True(schedule.Repeat);
            Assert.Equal("08:00", schedule.DailyTime);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LoadServerConfig_IsCaseInsensitive()
    {
        var path = Path.Combine(Path.GetTempPath(), $"listenersound-server-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
                {
                  "port": 5050,
                  "allowedIps": ["10.0.0.1"],
                  "audioFolder": "audios",
                  "clients": [{ "id": "PC1", "audioFile": "a.wav", "description": "desc" }]
                }
                """);

            var config = ConfigLoader.LoadServerConfig(path);

            Assert.Equal(5050, config.Port);
            Assert.Equal(["10.0.0.1"], config.AllowedIps);
            Assert.Equal("audios", config.AudioFolder);
            var client = Assert.Single(config.Clients);
            Assert.Equal("PC1", client.Id);
            Assert.Equal("a.wav", client.AudioFile);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
