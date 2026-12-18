using ListenerSound.Common;

namespace ListenerSound.Tests;

public class AppSettingsTests : IDisposable
{
    private readonly string _dir;
    private readonly string _path;

    public AppSettingsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"listenersound-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "app-settings.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void GetMode_MissingFile_ReturnsEmpty()
    {
        Assert.Equal("", AppSettings.GetMode(_path));
    }

    [Theory]
    [InlineData("server", "server")]
    [InlineData("client", "client")]
    [InlineData(" SERVER ", "server")]
    [InlineData("other", "")]
    [InlineData("", "")]
    public void SaveMode_NormalizesAndRoundTrips(string input, string expected)
    {
        AppSettings.SaveMode(_path, input);

        Assert.Equal(expected, AppSettings.GetMode(_path));
    }

    [Fact]
    public void GetMode_InvalidJson_ReturnsEmpty()
    {
        File.WriteAllText(_path, "not-json");

        Assert.Equal("", AppSettings.GetMode(_path));
    }

    [Fact]
    public void SaveMode_LeavesOnlyTargetFile()
    {
        AppSettings.SaveMode(_path, "server");

        var files = Directory.GetFiles(_dir).Select(Path.GetFileName).ToArray();
        Assert.Equal("app-settings.json", Assert.Single(files));
    }
}
