using ListenerSound.Common;

namespace ListenerSound.Tests;

public class LogFileTests
{
    [Theory]
    [InlineData("[red]Error[/]: archivo no encontrado", "Error: archivo no encontrado")]
    [InlineData("[bold cyan]Hola[/]", "Hola")]
    [InlineData("[yellow]A[/] y [cyan]B[/]", "A y B")]
    [InlineData("texto [sin cerrar", "texto [sin cerrar")]
    [InlineData("texto sin markup", "texto sin markup")]
    public void StripMarkup_RemovesSpectreTags(string input, string expected)
    {
        Assert.Equal(expected, LogFile.StripMarkup(input));
    }
}
