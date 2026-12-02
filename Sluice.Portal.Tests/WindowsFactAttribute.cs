namespace Sluice.Portal.Tests;

// Tests que solo pueden provocar su fallo con mecanismos de Windows (FileShare.None impide borrar
// un fichero abierto; una ACL que deniega WriteAttributes): fuera de Windows salen como Skipped.
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Solo en Windows: el fallo se provoca con un mecanismo de ficheros de Windows.";
        }
    }
}
