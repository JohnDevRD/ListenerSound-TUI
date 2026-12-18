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
