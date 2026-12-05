using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

[assembly: InternalsVisibleTo("Novolis.Analyzers.Tests")]

namespace Novolis.Analyzers.StackBoundaries;

/// <summary>
/// Longest <c>LibraryReference</c> chain reachable from a project.
/// A project reference continues the walk and does not add a hop.
/// </summary>
internal static class LibraryReferenceTrain
{
    internal const int DefaultHopLimit = 6;

    private static readonly Regex LibraryReferencePattern = new(
        "<LibraryReference\\s+[^>]*Include\\s*=\\s*\"([^\"]+)\"",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ProjectReferencePattern = new(
        "<ProjectReference\\s+[^>]*Include\\s*=\\s*\"([^\"]+)\"",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PackageMapPattern = new(
        "<NovolisPackageProject\\s+Include\\s*=\\s*\"([^\"]+)\">\\s*<ProjectPath>([^<]+)</ProjectPath>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal readonly struct Result
    {
        public Result(int hops, string route)
        {
            Hops = hops;
            Route = route;
        }

        public int Hops { get; }

        public string Route { get; }
    }

    internal static Result Measure(string projectPath)
    {
        var start = Path.GetFullPath(projectPath);
        var map = LoadMap(start);
        var cache = new Dictionary<string, Result>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return Walk(start);

        Result Walk(string path)
        {
            if (cache.TryGetValue(path, out var cached))
            {
                return cached;
            }

            var name = Path.GetFileNameWithoutExtension(path);
            if (!visiting.Add(path))
            {
                return new Result(-1, name);
            }

            if (!File.Exists(path))
            {
                visiting.Remove(path);
                var missing = new Result(0, name);
                cache[path] = missing;
                return missing;
            }

            var text = File.ReadAllText(path);
            var best = new Result(0, name);

            foreach (Match match in LibraryReferencePattern.Matches(text))
            {
                var id = match.Groups[1].Value;
                if (id.Length == 0 || id.IndexOf('$') >= 0)
                {
                    continue;
                }

                var route = id;
                var childHops = 0;
                if (map.TryGetValue(id, out var next) && File.Exists(next))
                {
                    var child = Walk(next);
                    if (child.Hops < 0)
                    {
                        continue;
                    }

                    childHops = child.Hops;
                    route = id + " -> " + child.Route;
                }

                var hops = 1 + childHops;
                if (hops > best.Hops)
                {
                    best = new Result(hops, name + " -> " + route);
                }
            }

            var directory = Path.GetDirectoryName(path) ?? string.Empty;
            foreach (Match match in ProjectReferencePattern.Matches(text))
            {
                var include = match.Groups[1].Value;
                if (include.Length == 0 || include.IndexOf('$') >= 0)
                {
                    continue;
                }

                var next = Path.GetFullPath(Path.Combine(directory, include.Replace('/', Path.DirectorySeparatorChar)));
                var child = Walk(next);
                if (child.Hops < 0)
                {
                    continue;
                }

                if (child.Hops > best.Hops)
                {
                    best = new Result(child.Hops, name + " -> " + child.Route);
                }
            }

            visiting.Remove(path);
            cache[path] = best;
            return best;
        }
    }

    private static Dictionary<string, string> LoadMap(string projectPath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var directory = Path.GetDirectoryName(projectPath);
        while (!string.IsNullOrEmpty(directory))
        {
            var props = Path.Combine(
                directory,
                "novolis-governance",
                "build",
                "generated",
                "Novolis.PackageToProject.props");
            if (File.Exists(props))
            {
                ParseMap(props, directory, map);
                return map;
            }

            var parent = Path.GetDirectoryName(directory);
            if (string.Equals(parent, directory, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            directory = parent;
        }

        return map;
    }

    private static void ParseMap(string propsPath, string libraryRoot, Dictionary<string, string> map)
    {
        var text = File.ReadAllText(propsPath);
        foreach (Match match in PackageMapPattern.Matches(text))
        {
            var path = match.Groups[2].Value
                .Replace("$(NovolisLibraryRoot)", libraryRoot)
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);
            map[match.Groups[1].Value] = path;
        }
    }
}
