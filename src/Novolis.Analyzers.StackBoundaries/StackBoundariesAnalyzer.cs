using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Novolis.Analyzers.StackBoundaries;

/// <summary>
/// Enforces Novolis stack boundary rules: BCL numerics, no <see cref="System.Numerics.Vector2"/>,
/// camera placement, Raylib/Simulation/Rendering reference constraints, Avalonia/MAUI/Blazor isolation,
/// Gaming graphics islands, and Math → Physics → Simulation → Gaming → Avalonia layer ranks.
/// </summary>
/// <remarks>
/// Diagnostic IDs: <c>NOV2001</c> duplicate numerics, <c>NOV2002</c> Vector2, <c>NOV2003</c> camera in Math,
/// <c>NOV2004</c> Raylib/Simulation cross-refs, <c>NOV2005</c> Raylib rendering scene refs,
/// <c>NOV2006</c> Avalonia refs outside Avalonia layer, <c>NOV2007</c> layer inversion,
/// <c>NOV2008</c> Rendering/Simulation cross-refs, <c>NOV2009</c> Gaming must not ref Raylib,
/// <c>NOV2010</c> MAUI refs outside MAUI layer, <c>NOV2011</c> MAUI ↔ Avalonia island,
/// <c>NOV2012</c> Blazor refs outside Blazor layer, <c>NOV2013</c> Blazor ↔ Avalonia/MAUI islands,
/// <c>NOV2015</c> Silk.NET outside novolis-silk, <c>NOV2016</c> Silk ↔ Rendering,
/// <c>NOV2017</c> Gaming must not ref Silk,
/// <c>NOV2018</c> LibraryReference train longer than 6.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class StackBoundariesAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor DuplicateNumericsRule = new(
        "NOV2001",
        "Do not duplicate BCL numerics types",
        "Type '{0}' mirrors System.Numerics; use BCL types in the Novolis stack",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor Vector2Rule = new(
        "NOV2002",
        "Vector2 is forbidden in the Novolis stack",
        "Use System.Numerics.Vector3 with Y = 0 for planar XZ",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor CameraInMathRule = new(
        "NOV2003",
        "Camera belongs in Simulation.View",
        "Move camera types to Novolis.Simulation.View",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor RaylibSimulationRefRule = new(
        "NOV2004",
        "Raylib and Simulation must not reference each other",
        "Assembly '{0}' must not reference '{1}'",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    private static readonly DiagnosticDescriptor RaylibRenderingSceneRefRule = new(
        "NOV2005",
        "Raylib must not reference rendering scene packages",
        "Assembly '{0}' must not reference '{1}' (scene/material types belong in novolis-rendering only)",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    private static readonly DiagnosticDescriptor AvaloniaOutsideLayerRule = new(
        "NOV2006",
        "Only Novolis.Avalonia.* libraries may depend on Avalonia",
        "Assembly '{0}' must not reference '{1}' — Avalonia UI packages are reserved for Novolis.Avalonia.* (apps compose Avalonia at the product layer)",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    private static readonly DiagnosticDescriptor LayerInversionRule = new(
        "NOV2007",
        "Lower stack layers must not reference higher layers",
        "Assembly '{0}' (layer {1}) must not reference '{2}' (layer {3}) — dependency direction is Math → Physics → Simulation → Gaming → Avalonia → Apps",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    private static readonly DiagnosticDescriptor RenderingSimulationRefRule = new(
        "NOV2008",
        "Rendering and Simulation must not reference each other",
        "Assembly '{0}' must not reference '{1}' — wire Rendering ↔ Simulation only in apps",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    private static readonly DiagnosticDescriptor GamingGraphicsIslandRule = new(
        "NOV2009",
        "Gaming must not reference Raylib",
        "Assembly '{0}' must not reference '{1}' — Novolis.Game.* sits on Sim and Render; apps compose Raylib",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    private static readonly DiagnosticDescriptor MauiOutsideLayerRule = new(
        "NOV2010",
        "Only Novolis.Maui.* libraries may depend on MAUI",
        "Assembly '{0}' must not reference '{1}' — Microsoft.Maui.* packages are reserved for Novolis.Maui.* (apps compose MAUI at the product layer)",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    private static readonly DiagnosticDescriptor MauiAvaloniaIslandRule = new(
        "NOV2011",
        "MAUI and Avalonia must not reference each other",
        "Assembly '{0}' must not reference '{1}' — wire MAUI ↔ Avalonia only in apps",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    private static readonly DiagnosticDescriptor BlazorOutsideLayerRule = new(
        "NOV2012",
        "Only Novolis.Blazor.* libraries may depend on Blazor",
        "Assembly '{0}' must not reference '{1}' — ASP.NET Core Blazor assemblies are reserved for Novolis.Blazor.* (apps compose Blazor at the product layer)",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    private static readonly DiagnosticDescriptor BlazorUiIslandRule = new(
        "NOV2013",
        "Blazor must not reference Avalonia or MAUI",
        "Assembly '{0}' must not reference '{1}' — wire Blazor ↔ Avalonia/MAUI only in apps",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    private static readonly DiagnosticDescriptor SilkNetOutsideSilkRepoRule = new(
        "NOV2015",
        "Silk.NET is reserved for novolis-silk",
        "Assembly '{0}' must not reference '{1}' — only novolis-silk may depend on Silk.NET",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    private static readonly DiagnosticDescriptor SilkRenderingIslandRule = new(
        "NOV2016",
        "Silk and Rendering must not reference each other",
        "Assembly '{0}' must not reference '{1}' — wire Silk ↔ Rendering only in apps and Novolis.Avalonia.*",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    private static readonly DiagnosticDescriptor GamingSilkIslandRule = new(
        "NOV2017",
        "Gaming must not reference Silk",
        "Assembly '{0}' must not reference '{1}' — Novolis.Game.* sits on Sim and Render; GAME composes Silk",
        "Novolis.Stack",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    private static readonly DiagnosticDescriptor LibraryReferenceTrainRule = new(
        "NOV2018",
        "LibraryReference train is longer than 6",
        "Project '{0}' has a LibraryReference train of {1} hops, past the limit of {2}: {3}",
        "Novolis.Stack",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        customTags: ["CompilationEnd"]);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [
        DuplicateNumericsRule,
        Vector2Rule,
        CameraInMathRule,
        RaylibSimulationRefRule,
        RaylibRenderingSceneRefRule,
        AvaloniaOutsideLayerRule,
        LayerInversionRule,
        RenderingSimulationRefRule,
        GamingGraphicsIslandRule,
        MauiOutsideLayerRule,
        MauiAvaloniaIslandRule,
        BlazorOutsideLayerRule,
        BlazorUiIslandRule,
        SilkNetOutsideSilkRepoRule,
        SilkRenderingIslandRule,
        GamingSilkIslandRule,
        LibraryReferenceTrainRule,
    ];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(AnalyzeType, SymbolKind.NamedType);
        context.RegisterSyntaxNodeAction(AnalyzeSyntax, SyntaxKind.IdentifierName, SyntaxKind.QualifiedName);
        context.RegisterCompilationStartAction(StartCompilation);
    }

    private static bool IsNumericStackAssembly(Compilation compilation)
    {
        var name = compilation.AssemblyName ?? string.Empty;
        return name.StartsWith("Novolis.Math.", StringComparison.Ordinal)
            || name.StartsWith("Novolis.Physics.", StringComparison.Ordinal)
            || name.StartsWith("Novolis.Simulation.", StringComparison.Ordinal);
    }

    private static bool IsNovolisLibraryAssembly(string assemblyName) =>
        assemblyName.StartsWith("Novolis.", StringComparison.Ordinal)
        && !assemblyName.EndsWith(".Unit", StringComparison.Ordinal)
        && !assemblyName.EndsWith(".Tests", StringComparison.Ordinal)
        && !assemblyName.Contains(".Unit.", StringComparison.Ordinal);

    /// <summary>
    /// Spine ranks (low → high). Null = not on the closed spine (still subject to Avalonia isolation).
    /// </summary>
    private static int? GetSpineRank(string assemblyName)
    {
        if (assemblyName.StartsWith("Novolis.Math.", StringComparison.Ordinal)
            || assemblyName.Equals("Novolis.Math", StringComparison.Ordinal))
        {
            return 0;
        }

        if (assemblyName.StartsWith("Novolis.Physics.", StringComparison.Ordinal)
            || assemblyName.Equals("Novolis.Physics", StringComparison.Ordinal))
        {
            return 1;
        }

        if (assemblyName.StartsWith("Novolis.Simulation.", StringComparison.Ordinal)
            || assemblyName.Equals("Novolis.Simulation", StringComparison.Ordinal))
        {
            return 2;
        }

        if (assemblyName.StartsWith("Novolis.Game.", StringComparison.Ordinal)
            || assemblyName.Equals("Novolis.Game", StringComparison.Ordinal))
        {
            return 3;
        }

        if (assemblyName.StartsWith("Novolis.Avalonia.", StringComparison.Ordinal)
            || assemblyName.Equals("Novolis.Avalonia", StringComparison.Ordinal))
        {
            return 4;
        }

        return null;
    }

    private static string SpineLayerName(int rank) => rank switch
    {
        0 => "Math",
        1 => "Physics",
        2 => "Simulation",
        3 => "Gaming",
        4 => "Avalonia",
        _ => UnknownSpineLayer(rank),
    };

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    private static string UnknownSpineLayer(int rank) => rank.ToString();

    private static bool IsAvaloniaAssembly(string refName) =>
        refName.Equals("Avalonia", StringComparison.Ordinal)
        || refName.StartsWith("Avalonia.", StringComparison.Ordinal);

    private static bool IsAvaloniaLayerAssembly(string assemblyName) =>
        assemblyName.StartsWith("Novolis.Avalonia.", StringComparison.Ordinal)
        || assemblyName.Equals("Novolis.Avalonia", StringComparison.Ordinal);

    private static bool IsMauiAssembly(string refName) =>
        refName.Equals("Microsoft.Maui", StringComparison.Ordinal)
        || refName.StartsWith("Microsoft.Maui.", StringComparison.Ordinal);

    private static bool IsMauiLayerAssembly(string assemblyName) =>
        assemblyName.StartsWith("Novolis.Maui.", StringComparison.Ordinal)
        || assemblyName.Equals("Novolis.Maui", StringComparison.Ordinal);

    private static bool IsBlazorAssembly(string refName) =>
        refName.Equals("Microsoft.AspNetCore.Components", StringComparison.Ordinal)
        || refName.StartsWith("Microsoft.AspNetCore.Components.", StringComparison.Ordinal);

    private static bool IsBlazorLayerAssembly(string assemblyName) =>
        assemblyName.StartsWith("Novolis.Blazor.", StringComparison.Ordinal)
        || assemblyName.Equals("Novolis.Blazor", StringComparison.Ordinal);

    private static bool IsGrandfatheredMauiAdapter(string assemblyName) =>
        assemblyName.Equals("Novolis.Audio.Voice.Platform.Maui", StringComparison.Ordinal);

    private static void StartCompilation(CompilationStartAnalysisContext context)
    {
        var sourceReferencedAssemblyNames = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        context.RegisterSyntaxNodeAction(
            nodeContext => CollectSourceReferencedAssemblyNames(nodeContext, sourceReferencedAssemblyNames),
            SyntaxKind.IdentifierName,
            SyntaxKind.QualifiedName);
        context.RegisterCompilationEndAction(
            compilationContext => AnalyzeCompilation(compilationContext, sourceReferencedAssemblyNames));
    }

    private static void CollectSourceReferencedAssemblyNames(
        SyntaxNodeAnalysisContext context,
        ConcurrentDictionary<string, byte> assemblyNames)
    {
        AddAssemblyName(assemblyNames, context.SemanticModel.GetSymbolInfo(context.Node, context.CancellationToken).Symbol);
        AddAssemblyName(assemblyNames, context.SemanticModel.GetTypeInfo(context.Node, context.CancellationToken).Type);
    }

    private static void AnalyzeCompilation(
        CompilationAnalysisContext context,
        ConcurrentDictionary<string, byte> sourceReferencedAssemblyNames)
    {
        ReportLibraryReferenceTrain(context);
        if (IsTrainOnly(context))
        {
            return;
        }

        var self = context.Compilation.AssemblyName ?? string.Empty;
        var selfRank = GetSpineRank(self);
        var usedReferenceNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var used in context.Compilation.GetUsedAssemblyReferences(context.CancellationToken))
        {
            var symbol = context.Compilation.GetAssemblyOrModuleSymbol(used);
            var usedName = symbol?.Name ?? string.Empty;
            if (!string.IsNullOrEmpty(usedName))
            {
                usedReferenceNames.Add(usedName);
            }
        }

        var usedSilkNet = usedReferenceNames.Any(IsSilkNetAssembly);
        var sourceMentionsSilkNet = SourceMentionsSilkNet(context.Compilation);

        foreach (var reference in context.Compilation.ReferencedAssemblyNames)
        {
            var refName = reference.Name ?? string.Empty;

            if (self.StartsWith("Novolis.Raylib.", StringComparison.Ordinal)
                && refName.StartsWith("Novolis.Simulation.", StringComparison.Ordinal))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    RaylibSimulationRefRule,
                    Location.None,
                    self,
                    refName));
            }

            if (self.StartsWith("Novolis.Simulation.", StringComparison.Ordinal)
                && refName.StartsWith("Novolis.Raylib.", StringComparison.Ordinal))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    RaylibSimulationRefRule,
                    Location.None,
                    self,
                    refName));
            }

            if (self.StartsWith("Novolis.Raylib.", StringComparison.Ordinal)
                && IsRenderingSceneAssembly(refName))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    RaylibRenderingSceneRefRule,
                    Location.None,
                    self,
                    refName));
            }

            // NOV2006: only Novolis.Avalonia.* libraries may take Avalonia UI package refs.
            if (IsNovolisLibraryAssembly(self)
                && !IsAvaloniaLayerAssembly(self)
                && IsAvaloniaAssembly(refName))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    AvaloniaOutsideLayerRule,
                    Location.None,
                    self,
                    refName));
            }

            // NOV2007: closed spine — lower must not reference higher.
            var refRank = GetSpineRank(refName);
            if (selfRank is int s && refRank is int r && s < r)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    LayerInversionRule,
                    Location.None,
                    self,
                    SpineLayerName(s),
                    refName,
                    SpineLayerName(r)));
            }

            // NOV2008: Rendering ↔ Simulation forbidden both ways.
            if ((IsRenderingAssembly(self) && IsSimulationAssembly(refName))
                || (IsSimulationAssembly(self) && IsRenderingAssembly(refName)))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    RenderingSimulationRefRule,
                    Location.None,
                    self,
                    refName));
            }

            // NOV2009: Gaming must not reference Raylib. Rendering is allowed (peer of Simulation).
            if (IsGamingAssembly(self) && IsRaylibAssembly(refName))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    GamingGraphicsIslandRule,
                    Location.None,
                    self,
                    refName));
            }

            // NOV2010: only Novolis.Maui.* libraries may take Microsoft.Maui.* refs.
            if (IsNovolisLibraryAssembly(self)
                && !IsMauiLayerAssembly(self)
                && !IsGrandfatheredMauiAdapter(self)
                && IsMauiAssembly(refName))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    MauiOutsideLayerRule,
                    Location.None,
                    self,
                    refName));
            }

            // NOV2011: MAUI ↔ Avalonia forbidden both ways.
            if ((IsMauiLayerAssembly(self) && (IsAvaloniaAssembly(refName) || IsAvaloniaLayerAssembly(refName)))
                || (IsAvaloniaLayerAssembly(self) && (IsMauiAssembly(refName) || IsMauiLayerAssembly(refName))))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    MauiAvaloniaIslandRule,
                    Location.None,
                    self,
                    refName));
            }

            // NOV2012: only Novolis.Blazor.* libraries may take ASP.NET Core Blazor refs.
            if (IsNovolisLibraryAssembly(self)
                && !IsBlazorLayerAssembly(self)
                && IsBlazorAssembly(refName)
                && sourceReferencedAssemblyNames.ContainsKey(refName))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    BlazorOutsideLayerRule,
                    Location.None,
                    self,
                    refName));
            }

            // NOV2013: Blazor, MAUI, and Avalonia remain independent UI islands.
            if ((IsBlazorLayerAssembly(self)
                    && (IsAvaloniaAssembly(refName)
                        || IsAvaloniaLayerAssembly(refName)
                        || IsMauiAssembly(refName)
                        || IsMauiLayerAssembly(refName)))
                || ((IsAvaloniaLayerAssembly(self) || IsMauiLayerAssembly(self))
                    && (IsBlazorAssembly(refName) || IsBlazorLayerAssembly(refName))))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    BlazorUiIslandRule,
                    Location.None,
                    self,
                    refName));
            }

            // NOV2015: Silk.NET only in novolis-silk (source must mention Silk.NET; transitive refs via Novolis.Silk do not count).
            if (usedSilkNet
                && sourceMentionsSilkNet
                && IsSilkNetAssembly(refName)
                && !IsSilkLayerAssembly(self)
                && !IsSilkRepoCompilation(context.Compilation))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    SilkNetOutsideSilkRepoRule,
                    Location.None,
                    self,
                    refName));
            }

            // NOV2016: Silk ↔ Rendering forbidden both ways.
            if ((IsSilkLayerAssembly(self) && IsRenderingAssembly(refName))
                || (IsRenderingAssembly(self) && IsSilkLayerAssembly(refName)))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    SilkRenderingIslandRule,
                    Location.None,
                    self,
                    refName));
            }

            // NOV2017: Gaming must not reference Silk.
            if (IsGamingAssembly(self) && IsSilkLayerAssembly(refName))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    GamingSilkIslandRule,
                    Location.None,
                    self,
                    refName));
            }
        }
    }

    private static bool IsSimulationAssembly(string name) =>
        name.StartsWith("Novolis.Simulation.", StringComparison.Ordinal)
        || name.Equals("Novolis.Simulation", StringComparison.Ordinal);

    private static bool IsRenderingAssembly(string name) =>
        name.StartsWith("Novolis.Rendering.", StringComparison.Ordinal)
        || name.Equals("Novolis.Rendering", StringComparison.Ordinal);

    private static bool IsRaylibAssembly(string name) =>
        name.StartsWith("Novolis.Raylib.", StringComparison.Ordinal)
        || name.Equals("Novolis.Raylib", StringComparison.Ordinal);

    private static bool IsSilkLayerAssembly(string name) =>
        name.StartsWith("Novolis.Silk.", StringComparison.Ordinal)
        || name.Equals("Novolis.Silk", StringComparison.Ordinal);

    private static bool IsSilkNetAssembly(string name) =>
        name.Equals("Silk.NET", StringComparison.Ordinal)
        || name.StartsWith("Silk.NET.", StringComparison.Ordinal);

    private static bool IsTrainOnly(CompilationAnalysisContext context) =>
        context.Options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue(
            "build_property.NovolisAnalyzerScope",
            out var scope)
        && scope.Equals("train", StringComparison.OrdinalIgnoreCase);

    private static void ReportLibraryReferenceTrain(CompilationAnalysisContext context)
    {
        var options = context.Options.AnalyzerConfigOptionsProvider.GlobalOptions;
        if (options.TryGetValue("build_property.NovolisLibraryReferenceAnalyzers", out var enabled)
            && enabled.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!options.TryGetValue("build_property.MSBuildProjectFullPath", out var projectPath)
            || string.IsNullOrWhiteSpace(projectPath)
            || !File.Exists(projectPath))
        {
            return;
        }

        var limit = LibraryReferenceTrain.DefaultHopLimit;
        if (options.TryGetValue("build_property.NovolisLibraryReferenceHopLimit", out var limitText)
            && int.TryParse(limitText, out var parsed)
            && parsed > 0)
        {
            limit = parsed;
        }

        var train = LibraryReferenceTrain.Measure(projectPath);
        if (train.Hops <= limit)
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            LibraryReferenceTrainRule,
            Location.None,
            Path.GetFileNameWithoutExtension(projectPath),
            train.Hops,
            limit,
            train.Route));
    }

    private static bool SourceMentionsSilkNet(Compilation compilation)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            var text = tree.GetText().ToString();
            if (text.Contains("Silk.NET", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddAssemblyName(ConcurrentDictionary<string, byte> assemblyNames, ISymbol? symbol)
    {
        var assemblyName = symbol?.ContainingAssembly?.Name;
        if (!string.IsNullOrEmpty(assemblyName))
        {
            assemblyNames.TryAdd(assemblyName!, 0);
        }
    }

    private static bool IsSilkRepoCompilation(Compilation compilation)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            var path = tree.FilePath.Replace('/', '\\');
            if (path.Contains(@"\novolis-silk\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsGamingAssembly(string name) =>
        name.StartsWith("Novolis.Game.", StringComparison.Ordinal)
        || name.Equals("Novolis.Game", StringComparison.Ordinal);

    private static bool IsRenderingSceneAssembly(string refName) =>
        refName is "Novolis.Rendering.Scene"
            or "Novolis.Rendering.Materials"
            or "Novolis.Rendering.Compile"
            or "Novolis.Rendering.Backends.Cpu"
            or "Novolis.Rendering.Backends.Igpu"
            or "Novolis.Rendering.Backends.Vulkan"
            or "Novolis.Rendering.DependencyInjection";

    private static void AnalyzeType(SymbolAnalysisContext context)
    {
        if (!IsNumericStackAssembly(context.Compilation))
            return;

        if (context.Symbol is not INamedTypeSymbol type)
            return;

        if (type.GetAttributes().Any(a => a.AttributeClass?.Name is "ObsoleteAttribute" or "Obsolete"))
            return;

        if (type.DeclaringSyntaxReferences.Length == 0)
            return;

        var syntax = type.DeclaringSyntaxReferences[0].GetSyntax(context.CancellationToken);
        if (syntax is ClassDeclarationSyntax { AttributeLists.Count: > 0 } classDecl
            && classDecl.AttributeLists.SelectMany(a => a.Attributes)
                .Any(a => a.Name.ToString().Contains("Obsolete", StringComparison.Ordinal)))
            return;

        if (syntax is StructDeclarationSyntax { AttributeLists.Count: > 0 } structDecl
            && structDecl.AttributeLists.SelectMany(a => a.Attributes)
                .Any(a => a.Name.ToString().Contains("Obsolete", StringComparison.Ordinal)))
            return;

        var name = type.Name;
        if (name is "Vector3d" or "Vector3D" or "Quaterniond" or "QuaternionD" or "Matrix4x4d"
            or "Vector2d" or "Vector2D")
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DuplicateNumericsRule,
                type.Locations[0],
                name));
        }

        if (name == "Camera"
            && type.ContainingNamespace?.ToDisplayString().StartsWith("Novolis.Math", StringComparison.Ordinal) == true)
        {
            context.ReportDiagnostic(Diagnostic.Create(CameraInMathRule, type.Locations[0]));
        }
    }

    private static void AnalyzeSyntax(SyntaxNodeAnalysisContext context)
    {
        if (!IsNumericStackAssembly(context.Compilation))
            return;

        var typeInfo = context.SemanticModel.GetTypeInfo(context.Node, context.CancellationToken);
        var type = typeInfo.Type ?? typeInfo.ConvertedType;
        if (type is null)
            return;

        if (type.ToDisplayString() == "System.Numerics.Vector2")
        {
            context.ReportDiagnostic(Diagnostic.Create(Vector2Rule, context.Node.GetLocation()));
        }
    }
}
