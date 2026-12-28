using System.Runtime.Versioning;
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

    [SupportedOSPlatform("windows")]
    TestChild Start(string source, CancellationToken ct)
    {
        string project = Directory.CreateDirectory(Path.Combine(_root, "game")).FullName;
        string attempts = Directory.CreateDirectory(Path.Combine(project, ".cluewren", "runs")).FullName;
        var id = Guid.NewGuid();
        var folder = Directory.CreateDirectory(Path.Combine(attempts, id.ToString())).FullName;
        var tests = Directory.CreateDirectory(Path.Combine(project, "CluewrenTests")).FullName;
        File.WriteAllText(Path.Combine(tests, "suite.json"), RegressionSuiteTests.Manifest);
        File.WriteAllText(Path.Combine(folder, "harness.cs"), source);
        using var trial = new LocalFolder(folder);
        return TestChild.Start(project, trial, id, 1, null, ct);
    }

    [Fact]
    public async Task An_isolated_child_describes_before_the_game_is_started()
    {
        if (!OperatingSystem.IsWindows()) return;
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

    [Theory]
    [InlineData("public sealed class Second : RegressionHarness { public override string StartMap { get; set; } = \"\"; public override TestDefinition Describe() => null!; public override CheckState Check(string id, TestSample sample) => CheckState.Met; }")]
    [InlineData("invalid C#")]
    [InlineData("#r \"other.dll\"")]
    [InlineData("#load \"other.cs\"")]
    public async Task Only_a_typed_failure_followed_by_an_orderly_exit_is_recoverable(string invalid)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        using var child = Start(invalid + "\n" + Source, ct);
        var message = await child.Receive(ct);
        Assert.Equal("prepareFailed", message.Kind);
        Assert.Equal("compile_error", message.Body<FailedPreparation>().ReasonCode);
        Assert.True((await child.Finish(ct)).CleanupOk);
    }

    [Fact]
    public void The_play_image_keeps_its_original_runtime_dependencies()
    {
        var play = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Cluewren.Child.deps.json"));
        var test = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Cluewren.TestChild.deps.json"));
        Assert.DoesNotContain("Microsoft.CodeAnalysis", play);
        Assert.DoesNotContain("Cluewren.TestChild", play);
        Assert.Contains("Microsoft.CodeAnalysis.CSharp", test);
    }
}
