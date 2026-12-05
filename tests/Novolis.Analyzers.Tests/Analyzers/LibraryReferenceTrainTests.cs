using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Novolis.Analyzers.StackBoundaries;
using TUnit.Core;

namespace Novolis.Analyzers.Tests.Analyzers;

public sealed class LibraryReferenceTrainTests
{
    [Test]
    public async Task SevenHopTrain_IsPastTheLimit()
    {
        using var root = new TempForest();
        var project = root.WriteChain(7);

        var train = LibraryReferenceTrain.Measure(project);

        await Assert.That(train.Hops).IsEqualTo(7);
    }

    [Test]
    public async Task SixHopTrain_StaysWithinTheLimit()
    {
        using var root = new TempForest();
        var project = root.WriteChain(6);

        var train = LibraryReferenceTrain.Measure(project);

        await Assert.That(train.Hops).IsEqualTo(6);
    }

    [Test]
    public async Task ProjectReference_DoesNotAddAHop()
    {
        using var root = new TempForest();
        var mid = root.WriteChain(6);
        var appDir = Path.Combine(root.Path, "host");
        Directory.CreateDirectory(appDir);
        var app = Path.Combine(appDir, "Host.csproj");
        var relative = Path.GetRelativePath(appDir, mid);
        File.WriteAllText(app, $"<Project><ItemGroup><ProjectReference Include=\"{relative}\" /></ItemGroup></Project>");

        var train = LibraryReferenceTrain.Measure(app);

        await Assert.That(train.Hops).IsEqualTo(6);
    }

    [Test]
    public async Task Cycle_StopsAtTheFirstHop()
    {
        using var root = new TempForest();
        var left = root.WritePackage("Novolis.Train.Left", "Novolis.Train.Right");
        root.WritePackage("Novolis.Train.Right", "Novolis.Train.Left");

        var train = LibraryReferenceTrain.Measure(left);

        await Assert.That(train.Hops).IsEqualTo(1);
    }

    [Test]
    public async Task Analyzer_ReportsNov2018_WhenTheTrainExceedsSix()
    {
        using var root = new TempForest();
        var project = root.WriteChain(7);

        var diagnostics = await AnalyzeAsync(
            project,
            scope: "train",
            referenceAvalonia: true,
            assemblyName: "Novolis.Simulation.Core");

        await Assert.That(diagnostics.Count(d => d.Id == "NOV2018")).IsEqualTo(1);
        await Assert.That(diagnostics.Any(d => d.Id == "NOV2006")).IsFalse();
    }

    [Test]
    public async Task Analyzer_DoesNotReportNov2018_WhenTheTrainIsSix()
    {
        using var root = new TempForest();
        var project = root.WriteChain(6);

        var diagnostics = await AnalyzeAsync(project, scope: "train", referenceAvalonia: false);

        await Assert.That(diagnostics.Any(d => d.Id == "NOV2018")).IsFalse();
    }

    [Test]
    public async Task TrainScope_DoesNotApplyLibraryLayerRules()
    {
        using var root = new TempForest();
        var project = root.WriteChain(1);

        var diagnostics = await AnalyzeAsync(
            project,
            scope: "train",
            referenceAvalonia: true,
            assemblyName: "Novolis.Simulation.Core");

        await Assert.That(diagnostics.Any(d => d.Id == "NOV2006")).IsFalse();
    }

    [Test]
    public async Task LibraryScope_StillReportsLayerRules()
    {
        using var root = new TempForest();
        var project = root.WriteChain(7);

        var diagnostics = await AnalyzeAsync(project, scope: "", referenceAvalonia: true, assemblyName: "Novolis.Simulation.Core");

        await Assert.That(diagnostics.Any(d => d.Id == "NOV2006")).IsTrue();
        await Assert.That(diagnostics.Any(d => d.Id == "NOV2018")).IsTrue();
    }

    [Test]
    public async Task CheckedOutForest_StaysWithinSixHops()
    {
        var forest = FindForest(AppContext.BaseDirectory) ?? FindForest(Directory.GetCurrentDirectory());
        var host = forest is null
            ? null
            : Path.Combine(forest, "novolis-apps", "tools", "MobileUxCapture", "MobileUxCapture.csproj");
        if (host is null || !File.Exists(host))
            throw new InvalidOperationException("MobileUxCapture was not found beside the analyzers checkout.");

        var train = LibraryReferenceTrain.Measure(host);
        var withinLimit = train.Hops <= LibraryReferenceTrain.DefaultHopLimit;
        await Assert.That(withinLimit ? "ok" : train.Route).IsEqualTo("ok");
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string projectPath,
        string scope,
        bool referenceAvalonia,
        string assemblyName = "Host")
    {
        var references = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        };
        if (referenceAvalonia)
        {
            references.Add(CSharpCompilation.Create("Avalonia")
                .AddReferences(MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
                .ToMetadataReference());
        }

        var tree = CSharpSyntaxTree.ParseText("namespace Host { public static class App { } }");
        var compilation = CSharpCompilation.Create(assemblyName, [tree], references);
        var provider = new ConfigProvider(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["build_property.MSBuildProjectFullPath"] = projectPath,
            ["build_property.NovolisAnalyzerScope"] = scope,
            ["build_property.NovolisLibraryReferenceHopLimit"] = "6",
        });
        var options = new AnalyzerOptions(ImmutableArray<AdditionalText>.Empty, provider);
        return await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new StackBoundariesAnalyzer()), options)
            .GetAnalyzerDiagnosticsAsync();
    }

    private static string? FindForest(string start)
    {
        var directory = start;
        while (!string.IsNullOrEmpty(directory))
        {
            if (File.Exists(Path.Combine(directory, "novolis-governance", "build", "generated", "Novolis.PackageToProject.props")))
            {
                return directory;
            }

            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }

    private sealed class TempForest : IDisposable
    {
        public TempForest()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "novolis-train-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string WriteChain(int hops)
        {
            for (var i = hops; i >= 1; i--)
            {
                var next = i == hops ? null : "Novolis.Train.P" + (i + 1);
                WritePackage("Novolis.Train.P" + i, next);
            }

            var appDir = System.IO.Path.Combine(Path, "app");
            Directory.CreateDirectory(appDir);
            var app = System.IO.Path.Combine(appDir, "App.csproj");
            File.WriteAllText(app, "<Project><ItemGroup><LibraryReference Include=\"Novolis.Train.P1\" /></ItemGroup></Project>");
            return app;
        }

        public string WritePackage(string id, string? libraryReference)
        {
            var dir = System.IO.Path.Combine(Path, id);
            Directory.CreateDirectory(dir);
            var project = System.IO.Path.Combine(dir, id + ".csproj");
            var reference = libraryReference is null
                ? string.Empty
                : $"<LibraryReference Include=\"{libraryReference}\" />";
            File.WriteAllText(project, $"<Project><ItemGroup>{reference}</ItemGroup></Project>");
            AppendMap(id, project);
            return project;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        private void AppendMap(string id, string project)
        {
            var generated = System.IO.Path.Combine(Path, "novolis-governance", "build", "generated");
            Directory.CreateDirectory(generated);
            var props = System.IO.Path.Combine(generated, "Novolis.PackageToProject.props");
            var relative = project.Substring(Path.Length).TrimStart(System.IO.Path.DirectorySeparatorChar);
            var entry = $"<NovolisPackageProject Include=\"{id}\"><ProjectPath>$(NovolisLibraryRoot)\\{relative}</ProjectPath></NovolisPackageProject>";
            var existing = File.Exists(props) ? File.ReadAllText(props) : "<Project><ItemGroup></ItemGroup></Project>";
            File.WriteAllText(props, existing.Replace("</ItemGroup>", entry + "</ItemGroup>"));
        }
    }

    private sealed class ConfigProvider : AnalyzerConfigOptionsProvider
    {
        private readonly ConfigOptions options;

        public ConfigProvider(Dictionary<string, string> values)
        {
            options = new ConfigOptions(values);
        }

        public override AnalyzerConfigOptions GlobalOptions => options;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => options;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => options;
    }

    private sealed class ConfigOptions : AnalyzerConfigOptions
    {
        private readonly Dictionary<string, string> values;

        public ConfigOptions(Dictionary<string, string> values)
        {
            this.values = values;
        }

        public override bool TryGetValue(string key, out string value)
        {
            if (values.TryGetValue(key, out var found) && found is not null)
            {
                value = found;
                return true;
            }

            value = string.Empty;
            return false;
        }
    }
}
