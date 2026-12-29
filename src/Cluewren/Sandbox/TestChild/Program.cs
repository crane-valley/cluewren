using System.Buffers;
using System.Text.Json;
using Cluewren.Kit;

namespace Cluewren.Sandbox.TestChild;

static class Program
{
    static int Main()
    {
        var reader = new LineReader(Console.OpenStandardInput(), 65536);
        var output = new LineWriter(Console.OpenStandardOutput());
        Console.SetOut(Console.Error);
        if (reader.Next() is not { } first)
            return 1;
        try
        {
            using var document = JsonDocument.Parse(first.Rented.AsMemory(0, first.Length));
            var init = document.RootElement;
            if (init.ValueKind != JsonValueKind.Object || !init.TryGetProperty("type", out var mode) ||
                mode.ValueKind != JsonValueKind.String || !mode.ValueEquals("regression-v1"))
                return 1;
            return new TestRunner(init, reader, output).Run();
        }
        finally { ArrayPool<byte>.Shared.Return(first.Rented); }
    }
}
