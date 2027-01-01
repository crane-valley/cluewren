using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cluewren.Mcp;

static class McpOutput
{
    const int StandardOutput = -11;
    const uint Pipe = 3;

    public static Stream Open()
    {
        if (OperatingSystem.IsWindows())
        {
            var output = GetStdHandle(StandardOutput);
            // Console.OpenStandardOutput treats writes to a broken Windows pipe as successful.
            if (GetFileType(output) == Pipe)
                return new AnonymousPipeClientStream(PipeDirection.Out, new SafePipeHandle(output, ownsHandle: false));
        }
        return Console.OpenStandardOutput();
    }

    [DllImport("kernel32.dll")]
    static extern nint GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    static extern uint GetFileType(nint handle);
}
