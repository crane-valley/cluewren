using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Cluewren.Kit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cluewren.Sandbox.TestChild;

static class TestCompiler
{
    const string Usings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        global using Cluewren.Kit;
        """;

    public static Type? Compile()
    {
        var runtime = Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory());
        var framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => string.Equals(Path.GetDirectoryName(path), runtime, StringComparison.OrdinalIgnoreCase))
            .Append(typeof(RegressionHarness).Assembly.Location)
            .Select(path => MetadataReference.CreateFromFile(path));
        var trees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(Usings) };
        foreach (var name in new[] { "harness.cs", "lib.cs" })
        {
            var path = Path.Combine("..", name);
            if (name == "lib.cs" && !File.Exists(path))
                continue;
            var source = File.ReadAllText(path, new UTF8Encoding(false, true));
            trees.Add(CSharpSyntaxTree.ParseText(source, path: name));
        }

        // Regular source only, with neither a reference resolver nor a source resolver.
        var compilation = CSharpCompilation.Create("Cluewren.Test", trees, framework,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release, concurrentBuild: false));
        using var dll = new MemoryStream();
        var result = compilation.Emit(dll);
        if (!result.Success)
        {
            foreach (var problem in result.Diagnostics.Where(p => p.Severity == DiagnosticSeverity.Error).Take(12))
            {
                var span = problem.Location.GetLineSpan();
                Console.Error.WriteLine($"{Path.GetFileName(span.Path)}({span.StartLinePosition.Line + 1}): " +
                    $"{problem.Id}: {problem.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}");
            }
            return null;
        }
        var assembly = Assembly.Load(dll.ToArray());
        var harnesses = assembly.GetTypes().Where(t => !t.IsAbstract && typeof(RegressionHarness).IsAssignableFrom(t)).ToArray();
        if (harnesses.Length == 1 && !harnesses[0].ContainsGenericParameters &&
            harnesses[0].GetConstructor(Type.EmptyTypes) != null)
            return harnesses[0];
        Console.Error.WriteLine("Define one concrete RegressionHarness with a public parameterless constructor.");
        return null;
    }
}
