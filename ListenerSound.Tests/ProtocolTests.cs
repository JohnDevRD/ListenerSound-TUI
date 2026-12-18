using ListenerSound.Common;

namespace ListenerSound.Tests;

public class ProtocolTests
{
    [Fact]
    public void BuildRegister_FormatsTokenAndId()
    {
        Assert.Equal("REGISTER:secret:PC1", Protocol.BuildRegister("secret", "PC1"));
    }

    [Theory]
    [InlineData("REGISTER:secret:PC1", "secret", "PC1")]
    [InlineData("REGISTER::PC1", "", "PC1")]
    [InlineData("REGISTER:tok:PC:1", "tok", "PC:1")]
    public void ParseRegister_ValidLine_ReturnsTokenAndId(string line, string expectedToken, string expectedId)
    {
        var (token, id) = Protocol.ParseRegister(line);

        Assert.Equal(expectedToken, token);
        Assert.Equal(expectedId, id);
    }

    [Theory]
    [InlineData("TRIGGER")]
    [InlineData("REGISTER:sin-separador")]
    [InlineData("register:tok:PC1")]
    [InlineData("")]
    public void ParseRegister_InvalidLine_ReturnsNulls(string line)
    {
        var (token, id) = Protocol.ParseRegister(line);

        Assert.Null(token);
        Assert.Null(id);
    }
}
