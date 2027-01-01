using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Cluewren.Kit;
using Cluewren.Regression;

namespace Cluewren.Tests;

public sealed class RegressionChildTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("cw-regression-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    internal const string Source = """
        public sealed class Example : RegressionHarness
        {
            public override string StartMap { get; set; } = "Assets/Chest.unity";
            public override TestDefinition Describe() =>
                new([TestRead.Bool("state")],
                    [TestItem.Initial("ready", 0), TestItem.Given("open", "chest", 0), TestItem.Expect("exit", "exit", 0)]);
            public override CheckState Check(string item, TestSample sample)
            {
                if (item == "ready") return sample.Bool("state") == false ? CheckState.Met : CheckState.Mismatch;
                if (sample.Outcome(item == "open" ? "chest" : "exit") == null) return CheckState.Pending;
                return sample.Bool("state") == true ? CheckState.Met : CheckState.Mismatch;
            }
            public override IReadOnlyList<TestInput> Options(string item, TestSample sample) =>
                [TestInput.Key("e", item == "open" ? "chest" : "exit")];
        }
        """;

    (string Project, string Folder, Guid Id) Prepare(string source)
    {
        string project = Directory.CreateDirectory(Path.Combine(_root, "game")).FullName;
        string attempts = Directory.CreateDirectory(Path.Combine(project, ".cluewren", "runs")).FullName;
        var id = Guid.NewGuid();
        var folder = Directory.CreateDirectory(Path.Combine(attempts, id.ToString())).FullName;
        var tests = Directory.CreateDirectory(Path.Combine(project, "CluewrenTests")).FullName;
        File.WriteAllText(Path.Combine(tests, "suite.json"), RegressionSuiteTests.Manifest);
        File.WriteAllText(Path.Combine(folder, "harness.cs"), source);
        return (project, folder, id);
    }

    [SupportedOSPlatform("windows")]
    TestChild Start(string source, CancellationToken ct, string? junit = null)
    {
        var (project, folder, id) = Prepare(source);
        using var trial = new LocalFolder(folder);
        return TestChild.Start(project, trial, id, 1, junit, ct);
    }

    [Test, RequiresWindows]
    public async Task An_idle_diagnostic_pipe_leaves_the_last_worker_for_the_child_protocol()
    {
        var (project, folder, id) = Prepare(Source);
        using var probe = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Cluewren.Tools.exe"))
        {
            UseShellExecute = false,
            ArgumentList = { "test-pipes", project, id.ToString() },
            RedirectStandardError = true,
        })!;
        var errors = probe.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await probe.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!probe.HasExited)
            {
                probe.Kill(entireProcessTree: true);
                await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            throw;
        }
        Assert.True(probe.ExitCode == 0, $"Exit {probe.ExitCode} {await errors.WaitAsync(timeout.Token)}");
        Assert.False(File.Exists(Path.Combine(folder, ".container")));
    }

    [SupportedOSPlatform("windows")]
    [Test, RequiresWindows]
    public async Task An_isolated_child_describes_before_the_game_is_started()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        using var child = Start(Source, ct);
        var message = await child.Receive(ct);
        Assert.Equal("describe", message.Kind);
        var description = message.Body<TestDescription>();
        Assert.Equal("Assets/Chest.unity", description.StartMap);
        Assert.Equal("exit", description.Definition.Items[^1].Id);
        var cleanup = await child.Finish(ct);
        Assert.True(cleanup.CleanupOk);
        Assert.Equal(0, cleanup.TeardownErrors);
    }

    [SupportedOSPlatform("windows")]
    [Test, RequiresWindows]
    [Arguments("public sealed class Second : RegressionHarness { public override string StartMap { get; set; } = \"\"; public override TestDefinition Describe() => null!; public override CheckState Check(string id, TestSample sample) => CheckState.Met; }")]
    [Arguments("invalid C#")]
    [Arguments("#r \"other.dll\"")]
    [Arguments("#load \"other.cs\"")]
    public async Task Only_a_typed_failure_followed_by_an_orderly_exit_is_recoverable(string invalid)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        using var child = Start(invalid + "\n" + Source, ct);
        var message = await child.Receive(ct);
        Assert.Equal("prepareFailed", message.Kind);
        Assert.Equal("compile_error", message.Body<FailedPreparation>().ReasonCode);
        Assert.True((await child.Finish(ct)).CleanupOk);
    }

    [SupportedOSPlatform("windows")]
    [Test, RequiresWindows]
    public async Task An_oversized_description_can_still_be_torn_down()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var source = Source.Replace("TestRead.Bool(\"state\")", "TestRead.Bool(new string('a', 70000))")
            .Replace("public override TestDefinition", "public override void Teardown() => throw new Exception(); public override TestDefinition");
        using var child = Start(source, timeout.Token);
        var message = await child.Receive(timeout.Token);
        Assert.Equal("prepareFailed", message.Kind);
        Assert.Equal("describe_exception", message.Body<FailedPreparation>().ReasonCode);
        var cleanup = await child.Finish(timeout.Token);
        Assert.False(cleanup.CleanupOk);
        Assert.Equal(1, cleanup.TeardownErrors);
    }

    [SupportedOSPlatform("windows")]
    [Test, RequiresWindows]
    public async Task Cancelling_a_reply_leaves_the_child_available_for_bounded_cleanup()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var child = Start(Source, deadline.Token);
        Assert.Equal("describe", (await child.Receive(deadline.Token)).Kind);
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => child.Reply(1, null, new CancellationToken(canceled: true)));
        Assert.True(child.AwaitingReply);
        Assert.True((await child.Finish(deadline.Token)).CleanupOk);
    }

    [Test]
    public void The_play_image_keeps_its_original_runtime_dependencies()
    {
        var play = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Cluewren.Child.deps.json"));
        var test = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Cluewren.TestChild.deps.json"));
        Assert.DoesNotContainSubstring("Microsoft.CodeAnalysis", play);
        Assert.DoesNotContainSubstring("Cluewren.TestChild", play);
        Assert.Contains("Microsoft.CodeAnalysis.CSharp", test);
    }

    [SupportedOSPlatform("windows")]
    [Test, RequiresWindows]
    [Arguments("Assets", FileSystemRights.WriteData)]
    [Arguments("Assets/long", FileSystemRights.ReadData)]
    [Arguments("Assets/many", FileSystemRights.ReadData)]
    [Arguments("CluewrenTests", FileSystemRights.ReadData)]
    [Arguments(".cluewren/runs", FileSystemRights.DeleteSubdirectoriesAndFiles)]
    [Arguments(".cluewren/memory", FileSystemRights.ReadData)]
    [Arguments("junit", FileSystemRights.CreateFiles)]
    public void A_broad_package_grant_blocks_execution_even_if_the_xml_does_not_exist(string name, FileSystemRights right)
    {
        var path = name == "junit" ? Path.Combine(_root, name) : Path.Combine(_root, "game", name);
        if (name == "Assets/many")
        {
            Directory.CreateDirectory(path);
            for (int i = 0; i < 520; i++) File.WriteAllText(Path.Combine(path, $"{i}.txt"), "");
            path = Path.Combine(path, "protected");
        }
        if (name == "Assets/long")
            path = Path.Combine(path, new string('x', 150), new string('y', 140));
        var info = Directory.CreateDirectory(path);
        var acl = info.GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!, right, AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-15-2-1"), right, AccessControlType.Allow));
        info.SetAccessControl(acl);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var error = Assert.ThrowsExactly<TestError>(() =>
        {
            using var child = Start(Source, timeout.Token, name == "junit" ? path : null);
        });
        Assert.Equal(Reason.IsolationError, error.Reason);
        Assert.Empty(Directory.EnumerateFiles(_root, ".container", SearchOption.AllDirectories));
    }

    [SupportedOSPlatform("windows")]
    [Test, RequiresWindows]
    [Arguments("junit", InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly)]
    [Arguments("junit", InheritanceFlags.ContainerInherit, PropagationFlags.InheritOnly)]
    [Arguments(".cluewren/runs", InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly | PropagationFlags.NoPropagateInherit)]
    [Arguments("Assets", InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit, PropagationFlags.InheritOnly)]
    public void Future_children_of_protected_directories_cannot_inherit_package_access(
        string name, InheritanceFlags inheritance, PropagationFlags propagation)
    {
        string path = name == "junit" ? Path.Combine(_root, name) : Path.Combine(_root, "game", name);
        var info = Directory.CreateDirectory(path);
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-15-2-1"),
            FileSystemRights.ReadData, inheritance, propagation, AccessControlType.Allow));
        info.SetAccessControl(acl);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var error = Assert.ThrowsExactly<TestError>(() =>
        {
            using var child = Start(Source, timeout.Token, name == "junit" ? path : null);
        });
        Assert.Equal(Reason.IsolationError, error.Reason);
        Assert.Contains("inherit", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFiles(_root, ".container", SearchOption.AllDirectories));
    }

    [SupportedOSPlatform("windows")]
    [Test, RequiresWindows]
    public void Reclaiming_abandoned_profiles_never_takes_a_live_claim_or_adds_one_to_a_report()
    {
        using var runs = new LocalFolder(_root);
        using var report = runs.NewDirectory(Guid.NewGuid());
        using var active = runs.NewDirectory(Guid.NewGuid());
        using var abandoned = runs.NewDirectory(Guid.NewGuid());
        abandoned.Create(".container").Dispose();
        string data = Path.Combine(report.Root, "results.json");
        File.WriteAllText(data, "incomplete");
        using var claim = active.Create(".container");
        TestChild.RetireLeftovers(runs);
        Assert.Equal("incomplete", File.ReadAllText(data));
        Assert.False(File.Exists(Path.Combine(report.Root, ".container")));
        Assert.True(File.Exists(Path.Combine(active.Root, ".container")));
        Assert.False(File.Exists(Path.Combine(abandoned.Root, ".container")));
    }
}
