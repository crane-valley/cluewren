using System.Runtime.Versioning;
using Cluewren.Regression;

namespace Cluewren.Tools;

[SupportedOSPlatform("windows")]
static class TestPipes
{
    public static int Run(string project, Guid id)
    {
        ThreadPool.GetMinThreads(out _, out int minIo);
        ThreadPool.GetMaxThreads(out _, out int maxIo);
        if (!ThreadPool.SetMinThreads(1, minIo) || !ThreadPool.SetMaxThreads(1, maxIo))
            return Fail("Could not limit the probe to one worker.");

        using var trial = new LocalFolder(Path.Combine(project, ".cluewren", "runs", id.ToString()));
        using var child = TestChild.Start(project, trial, id, 1, null, CancellationToken.None);
        // A managed timer needs the very worker whose starvation this process is checking.
        var first = child.Receive(CancellationToken.None);
        if (!first.Wait(TimeSpan.FromSeconds(30)))
            return Fail("The child could not deliver its description.");
        if (first.Result.Kind != "describe") return Fail(first.Result.Kind);
        var finish = child.Finish(CancellationToken.None);
        if (!finish.Wait(TimeSpan.FromSeconds(15)))
            return Fail("The child could not complete cleanup.");
        return finish.Result.CleanupOk ? 0 : 1;
    }

    static int Fail(string reason)
    {
        Console.Error.WriteLine(reason);
        return 1;
    }
}
