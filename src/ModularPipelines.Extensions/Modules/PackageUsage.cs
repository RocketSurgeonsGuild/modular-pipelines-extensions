using System.Collections.Immutable;
using System.IO.Enumeration;
using System.Text.Json;
using System.Xml.Linq;

namespace Rocket.Surgery.ModularPipelines.Extensions.Modules;

/// <summary>The kinds of package item <see cref="RemoveUnusedDependenciesModule" /> reads from an evaluation.</summary>
internal enum PackageItemKind
{
    PackageReference,
    GlobalPackageReference,
    PackageVersion,
}

/// <summary>A package item of an evaluated project.</summary>
/// <param name="Kind">The item type.</param>
/// <param name="Id">The package id.</param>
/// <param name="DefiningFile">The file that declares the item (<c>DefiningProjectFullPath</c>): the project, an import, or an SDK's file.</param>
internal sealed record PackageItem(PackageItemKind Kind, string Id, string? DefiningFile);

/// <summary>What one evaluation of a project said about its packages: its outer build, or the build of one of its target frameworks.</summary>
/// <param name="Project">The project file, or the entry point of a file-based app.</param>
/// <param name="TargetFramework">The target framework it was evaluated for; none for the outer build of a multi-targeted project.</param>
/// <param name="TargetFrameworks">Every framework it targets, when it is multi-targeted.</param>
/// <param name="AssetsFile">Where restore writes its <c>project.assets.json</c>.</param>
/// <param name="TransitivePinning">Whether <c>CentralPackageTransitivePinningEnabled</c> is on, so a <c>PackageVersion</c> pins transitive packages too.</param>
/// <param name="Items">Its <c>PackageReference</c>, <c>GlobalPackageReference</c> and <c>PackageVersion</c> items.</param>
internal sealed record PackageEvaluation(
    string Project,
    string? TargetFramework,
    ImmutableArray<string> TargetFrameworks,
    string? AssetsFile,
    bool TransitivePinning,
    ImmutableArray<PackageItem> Items
)
{
    /// <summary>Whether this is the outer build of a multi-targeted project, whose items leave out those conditioned on a framework.</summary>
    public bool IsMultiTargetedOuterBuild => TargetFramework is not { Length: > 0 } && TargetFrameworks.Length > 1;
}

/// <summary>The packages a <c>project.assets.json</c> lists.</summary>
/// <param name="Direct">The packages the project references, in any of its target frameworks.</param>
/// <param name="Graph">Every package restore resolved, transitive ones included.</param>
internal sealed record AssetsPackages(ImmutableHashSet<string> Direct, ImmutableHashSet<string> Graph);

/// <summary>What a file-based app's directives say.</summary>
/// <param name="Packages">The packages its <c>#:package</c> directives name.</param>
internal sealed record FileBasedApp(ImmutableArray<string> Packages);

/// <summary>Reads which packages a repository uses, and removes the entries it does not need, for <see cref="RemoveUnusedDependenciesModule" />.</summary>
internal static class PackageUsage
{
    /// <summary>The target <see cref="InfoTargetsContent" /> declares.</summary>
    public const string InfoTarget = "_RocketSurgeryPackages";

    /// <summary>The item <see cref="InfoTarget" /> returns.</summary>
    public const string InfoItem = "_RocketSurgeryPackage";

    /// <summary>
    ///     The target run in every project: one item for the project, and one for each package item with the file that declares it. The
    ///     items are those evaluation produced, so a package an SDK adds is there with the SDK's file as the one that declares it.
    /// </summary>
    public const string InfoTargetsContent = $"""
        <Project>
          <Target Name="{InfoTarget}" Returns="@({InfoItem})">
            <ItemGroup>
              <{InfoItem} Include="$(MSBuildProjectFullPath)" Kind="Project" ProjectAssetsFile="$(ProjectAssetsFile)"
                          CentralPackageTransitivePinningEnabled="$(CentralPackageTransitivePinningEnabled)"
                          TargetFramework="$(TargetFramework)" TargetFrameworks="$(TargetFrameworks)" />
              <{InfoItem} Include="@(PackageReference->'%(Identity)')" Kind="PackageReference" Project="$(MSBuildProjectFullPath)"
                          DefiningFile="%(PackageReference.DefiningProjectFullPath)" />
              <{InfoItem} Include="@(GlobalPackageReference->'%(Identity)')" Kind="GlobalPackageReference" Project="$(MSBuildProjectFullPath)"
                          DefiningFile="%(GlobalPackageReference.DefiningProjectFullPath)" />
              <{InfoItem} Include="@(PackageVersion->'%(Identity)')" Kind="PackageVersion" Project="$(MSBuildProjectFullPath)"
                          DefiningFile="%(PackageVersion.DefiningProjectFullPath)" />
            </ItemGroup>
          </Target>
        </Project>
        """;

    /// <summary>The <c>-getItem</c> and <c>-getProperty</c> arguments that evaluate one project for <see cref="ParseItems" />.</summary>
    public static ImmutableArray<string> GetItemArguments { get; } =
    [
        "-getItem:PackageReference",
        "-getItem:GlobalPackageReference",
        "-getItem:PackageVersion",
        "-getProperty:ProjectAssetsFile",
        "-getProperty:CentralPackageTransitivePinningEnabled",
        "-getProperty:TargetFramework",
        "-getProperty:TargetFrameworks",
    ];

    /// <summary>Reads what <see cref="InfoTarget" /> returned for each project, as <c>-getTargetResult</c> prints it.</summary>
    public static ImmutableArray<PackageEvaluation> ParseTargetResult(string output)
    {
        using var document = JsonDocument.Parse(JsonOf(output));
        if (!document.RootElement.TryGetProperty("TargetResults", out var targetResults)
         || !targetResults.TryGetProperty(MSBuildEvaluation.CollectTarget, out var collect)
         || !collect.TryGetProperty("Items", out var items))
        {
            return [];
        }

        var projects = new Dictionary<string, (JsonElement? Project, List<PackageItem> Items)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.EnumerateArray())
        {
            var identity = Get(item, "Identity");
            if (identity is not { Length: > 0 }) continue;

            if (Get(item, "Kind") == "Project")
            {
                var entry = projects.GetValueOrDefault(identity, (null, []));
                projects[identity] = (item, entry.Items);
            }
            else if (Get(item, "Project") is { Length: > 0 } project && Enum.TryParse<PackageItemKind>(Get(item, "Kind"), ignoreCase: false, out var kind))
            {
                var entry = projects.GetValueOrDefault(project, (null, []));
                entry.Items.Add(new(kind, identity, NullIfEmpty(Get(item, "DefiningFile"))));
                projects[project] = entry;
            }
        }

        return
        [
            .. projects
              .Where(pair => pair.Value.Project is { })
              .Select(pair =>
                   {
                       var project = pair.Value.Project!.Value;
                       return new PackageEvaluation(
                           pair.Key,
                           NullIfEmpty(Get(project, "TargetFramework")),
                           SplitFrameworks(Get(project, "TargetFrameworks")),
                           NullIfEmpty(Get(project, "ProjectAssetsFile")),
                           IsTrue(Get(project, "CentralPackageTransitivePinningEnabled")),
                           [.. pair.Value.Items]
                       );
                   }
               ),
        ];
    }

    /// <summary>Reads what <c>-getItem</c> and <c>-getProperty</c> (<see cref="GetItemArguments" />) printed for one project.</summary>
    /// <param name="output">What MSBuild printed.</param>
    /// <param name="project">The project, or the entry point of a file-based app.</param>
    /// <param name="targetFramework">The target framework it was evaluated for, if one was chosen.</param>
    public static PackageEvaluation ParseItems(string output, string project, string? targetFramework)
    {
        using var document = JsonDocument.Parse(JsonOf(output));
        var properties = document.RootElement.TryGetProperty("Properties", out var p) ? p : default;
        var items = ImmutableArray.CreateBuilder<PackageItem>();
        if (document.RootElement.TryGetProperty("Items", out var itemTypes))
        {
            foreach (var kind in Enum.GetValues<PackageItemKind>())
            {
                if (!itemTypes.TryGetProperty(kind.ToString(), out var list)) continue;

                foreach (var item in list.EnumerateArray())
                {
                    if (Get(item, "Identity") is { Length: > 0 } id)
                    {
                        items.Add(new(kind, id, NullIfEmpty(Get(item, "DefiningProjectFullPath"))));
                    }
                }
            }
        }

        return new(
            project,
            NullIfEmpty(Property("TargetFramework")) ?? targetFramework,
            SplitFrameworks(Property("TargetFrameworks")),
            NullIfEmpty(Property("ProjectAssetsFile")),
            IsTrue(Property("CentralPackageTransitivePinningEnabled")),
            items.ToImmutable()
        );

        string? Property(string name) => properties.ValueKind == JsonValueKind.Object ? Get(properties, name) : null;
    }

    /// <summary>Reads the packages a <c>project.assets.json</c> lists.</summary>
    public static AssetsPackages ParseAssets(string json)
    {
        using var document = JsonDocument.Parse(json);
        var direct = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        var graph = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        if (document.RootElement.TryGetProperty("project", out var project)
         && project.TryGetProperty("frameworks", out var frameworks)
         && frameworks.ValueKind == JsonValueKind.Object)
        {
            foreach (var framework in frameworks.EnumerateObject())
            {
                if (!framework.Value.TryGetProperty("dependencies", out var dependencies) || dependencies.ValueKind != JsonValueKind.Object) continue;

                foreach (var dependency in dependencies.EnumerateObject()) direct.Add(dependency.Name);
            }
        }

        if (document.RootElement.TryGetProperty("libraries", out var libraries) && libraries.ValueKind == JsonValueKind.Object)
        {
            foreach (var library in libraries.EnumerateObject())
            {
                if (Get(library.Value, "type") is not "package") continue;

                graph.Add(library.Name.Split('/', 2)[0]);
            }
        }

        return new(direct.ToImmutable(), graph.ToImmutable());
    }

    /// <summary>
    ///     Reads a file-based app's directives: the <c>#:</c> lines at the top of the file, before any code. A file without them is not an
    ///     app, so a test that keeps a directive in a string further down is not taken for one.
    /// </summary>
    /// <returns>The app, or <see langword="null" /> when the file has no directives.</returns>
    public static FileBasedApp? ReadFileBasedApp(string text)
    {
        var packages = ImmutableArray.CreateBuilder<string>();
        var isApp = false;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#!", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
            if (!trimmed.StartsWith("#:", StringComparison.Ordinal)) break;

            isApp = true;
            if (trimmed.StartsWith("#:package ", StringComparison.Ordinal))
            {
                // #:package Name@Version: only the name is what a PackageVersion lists.
                var name = trimmed["#:package ".Length..].Split('@', 2)[0].Trim();
                if (name.Length > 0) packages.Add(name);
            }
        }

        return isApp ? new(packages.ToImmutable()) : null;
    }

    /// <summary>
    ///     The words an MSBuild file uses in its attributes and element text, other than the <c>Include</c> and <c>Version</c> of a
    ///     <c>PackageVersion</c>: the packages its items reference, and those its build logic reads a pin of by name, such as
    ///     <c>@(PackageVersion->WithMetadataValue('Identity', 'Some.Package'))</c> or a property set to a package id. Comments don't count.
    /// </summary>
    public static IEnumerable<string> Mentions(XDocument document)
    {
        foreach (var element in document.Descendants())
        {
            var isVersion = element.Name.LocalName == "PackageVersion";
            foreach (var attribute in element.Attributes())
            {
                if (attribute.IsNamespaceDeclaration || ( isVersion && attribute.Name.LocalName is "Include" or "Version" )) continue;

                foreach (var word in Words(attribute.Value)) yield return word;
            }

            foreach (var text in element.Nodes().OfType<XText>())
            {
                foreach (var word in Words(text.Value)) yield return word;
            }
        }

        static string[] Words(string value) => value.Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    // Package ids are letters, digits, '.', '-' and '_'; anything else MSBuild puts around one separates it.
    private static readonly char[] WordSeparators = [' ', '\t', '\r', '\n', ';', ',', '\'', '"', '(', ')', '[', ']', '{', '}', '=', '!', '<', '>', '|', '&', '@', '$', '%', ':'];

    /// <summary>Whether C# source names the package in a string, as a test that scaffolds a project with the repository's versions does.</summary>
    public static bool MentionsQuoted(string text, string id) => text.Contains($"\"{id}\"", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a package id matches one of the patterns (<c>*</c> and <c>?</c> wildcards), ignoring case.</summary>
    public static bool MatchesAny(IEnumerable<string> patterns, string id) =>
        patterns.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, id, ignoreCase: true));

    /// <summary>
    ///     The packages the evaluated projects use: every package they reference, those an SDK or a target adds included; the packages
    ///     restore saw them reference; and, for a project that pins transitive packages centrally, every package restore resolved for it.
    /// </summary>
    /// <param name="evaluations">The evaluations.</param>
    /// <param name="readAssets">Reads a <c>project.assets.json</c>; <see langword="null" /> when there is none.</param>
    public static ImmutableHashSet<string> Used(IEnumerable<PackageEvaluation> evaluations, Func<string, AssetsPackages?> readAssets)
    {
        var used = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var evaluation in evaluations)
        {
            used.UnionWith(evaluation.Items.Where(item => item.Kind != PackageItemKind.PackageVersion).Select(item => item.Id));
            if (evaluation.AssetsFile is not { } assetsFile || readAssets(assetsFile) is not { } assets) continue;

            used.UnionWith(assets.Direct);
            if (evaluation.TransitivePinning) used.UnionWith(assets.Graph);
        }

        return used.ToImmutable();
    }

    /// <summary>
    ///     The files that declare a <c>PackageVersion</c> for a project that could not be evaluated, as far as can be told: the nearest
    ///     <c>Directory.Packages.props</c> above it, and every file that declares a <c>PackageVersion</c> for an evaluated project with the
    ///     same nearest one. Nothing is removed from them, since what that project uses is unknown.
    /// </summary>
    /// <param name="evaluations">The evaluations that succeeded.</param>
    /// <param name="failedProjects">The projects that could not be evaluated.</param>
    /// <param name="nearestPackagesProps">Finds the nearest <c>Directory.Packages.props</c> above a project.</param>
    public static ImmutableHashSet<string> UnsafeVersionFiles(
        IEnumerable<PackageEvaluation> evaluations,
        IEnumerable<string> failedProjects,
        Func<string, string?> nearestPackagesProps
    )
    {
        var failedGroups = failedProjects.Select(nearestPackagesProps).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (failedGroups.Count == 0) return [];

        var files = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        files.UnionWith(failedGroups);
        foreach (var evaluation in evaluations)
        {
            if (nearestPackagesProps(evaluation.Project) is not { } group || !failedGroups.Contains(group)) continue;

            files.UnionWith(evaluation.Items.Where(item => item.Kind == PackageItemKind.PackageVersion).Select(item => item.DefiningFile).OfType<string>());
        }

        return files.ToImmutable();
    }

    /// <summary>The nearest <c>Directory.Packages.props</c> at or above the project's folder, as far up as the root.</summary>
    public static string? NearestPackagesProps(string project, string root)
    {
        var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (var directory = Path.GetDirectoryName(Path.GetFullPath(project)); directory is { }; directory = Path.GetDirectoryName(directory))
        {
            var file = Path.Combine(directory, "Directory.Packages.props");
            if (File.Exists(file)) return file;
            if (string.Equals(Path.TrimEndingDirectorySeparator(directory), rootPath, StringComparison.OrdinalIgnoreCase)) break;
        }

        return null;
    }

    /// <summary>
    ///     The packages a <c>GlobalPackageReference</c> covers in every evaluation of the project, so a <c>PackageReference</c> to one in the
    ///     project file only repeats it.
    /// </summary>
    public static ImmutableHashSet<string> GlobalReferences(IEnumerable<PackageEvaluation> evaluationsOfProject)
    {
        HashSet<string>? globals = null;
        foreach (var evaluation in evaluationsOfProject)
        {
            var these = evaluation.Items.Where(item => item.Kind == PackageItemKind.GlobalPackageReference).Select(item => item.Id);
            if (globals is null) globals = new(these, StringComparer.OrdinalIgnoreCase);
            else globals.IntersectWith(these);
        }

        return globals?.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
    }

    /// <summary>The <c>PackageVersion</c> entries of packages nothing uses, with their package ids.</summary>
    public static ImmutableArray<(XElement Element, string Id)> UnusedVersions(XDocument document, Func<string, bool> isUsed) =>
        [
            .. StaticItems(document, "PackageVersion")
              .Select(element => (Element: element, Id: element.Attribute("Include")?.Value.Trim()))
              .Where(entry => entry.Id is { } id && IsLiteralId(id) && !isUsed(id))
              .Select(entry => (entry.Element, entry.Id!)),
        ];

    /// <summary>
    ///     The <c>PackageReference</c> entries that only repeat a <c>GlobalPackageReference</c>, with their package ids: those with nothing
    ///     but an <c>Include</c>, since metadata such as <c>PrivateAssets</c> or <c>Aliases</c> changes what the reference does.
    /// </summary>
    public static ImmutableArray<(XElement Element, string Id)> RepeatedGlobalReferences(XDocument document, IReadOnlySet<string> globals) =>
        globals.Count == 0
            ? []
            :
            [
                .. StaticItems(document, "PackageReference")
                  .Where(element => !element.HasElements
                                    && element.Attributes().All(attribute => attribute.IsNamespaceDeclaration || attribute.Name.LocalName == "Include"))
                  .Select(element => (Element: element, Id: element.Attribute("Include")?.Value.Trim()))
                  .Where(entry => entry.Id is { } id && IsLiteralId(id) && globals.Contains(id))
                  .Select(entry => (entry.Element, entry.Id!)),
            ];

    /// <summary>The items of a type declared outside targets, whatever the document's namespace.</summary>
    private static List<XElement> StaticItems(XDocument document, string itemType) =>
        [
            .. document
              .Descendants()
              .Where(element => element.Name.LocalName == itemType
                                && element.Parent?.Name.LocalName == "ItemGroup"
                                && !element.Ancestors().Any(ancestor => ancestor.Name.LocalName == "Target")),
        ];

    /// <summary>Whether an <c>Include</c> names one package, without a property, item or wildcard.</summary>
    private static bool IsLiteralId(string id) => id.Length > 0 && id.IndexOfAny(['$', '@', '%', '*', '?', ';']) < 0;

    private static ImmutableArray<string> SplitFrameworks(string? frameworks) =>
        frameworks is { Length: > 0 }
            ? [.. frameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)]
            : [];

    private static bool IsTrue(string? value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static string? NullIfEmpty(string? value) => value is { Length: > 0 } ? value : null;

    private static string? Get(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The JSON in what MSBuild printed, without any line before or after it.</summary>
    private static string JsonOf(string output)
    {
        var start = output.IndexOf('{', StringComparison.Ordinal);
        var end = output.LastIndexOf('}');
        return start >= 0 && end > start ? output[start..( end + 1 )] : output;
    }
}
