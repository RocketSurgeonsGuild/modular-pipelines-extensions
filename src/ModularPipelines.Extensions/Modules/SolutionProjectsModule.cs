using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.VisualStudio.SolutionPersistence.Serializer;

namespace Rocket.Surgery.ModularPipelines.Extensions.Modules;

/// <summary>
///     Lists the projects of the solution, asking MSBuild for each one's assembly name, target frameworks and whether it is a test project
///     or packable.
///     Depends on <see cref="RestoreSolutionModule" />, since a project's packages (including its test SDK, which sets
///     <see cref="Project.IsTestProject" />) must be restored before MSBuild can evaluate it.
/// </summary>
/// <remarks>
///     <para>
///         Every project is evaluated in one MSBuild process: a generated project calls a small target in each of them (imported through
///         <c>CustomAfterMicrosoftCommonTargets</c> and <c>CustomAfterMicrosoftCommonCrossTargetingTargets</c>), and a second pass asks
///         the multi-targeted ones that did not say whether they are a test project with their first target framework chosen, since a
///         test framework package usually sets <c>IsTestProject</c> per target framework. One process per project, as before, spent a
///         minute or more of processor time beside the solution build on a 4-core CI runner.
///     </para>
///     <para>
///         <see cref="PackSolutionModule" /> reads the packable projects, and <see cref="TestSolutionModule" /> in
///         <see cref="TestMode.PerProject" /> mode the test projects.
///     </para>
/// </remarks>
/// <param name="sharedSettings">The settings shared by every module.</param>
/// <param name="settings">The solution to list.</param>
[DependsOn<RestoreSolutionModule>]
public partial class SolutionProjectsModule(SharedSettings sharedSettings, SolutionSettings settings = null!)
    : Module<ImmutableList<SolutionProjectsModule.Project>>
{
    private const int Attempts = 2;
    private const string InfoTarget = "_RocketSurgeryProjectInfo";
    private const string InfoItem = "_RocketSurgeryProjectInfo";

    /// <summary>A project of the solution, as MSBuild evaluates it.</summary>
    /// <param name="ProjectPath">The path the solution lists it under.</param>
    /// <param name="AssemblyName">The assembly it builds.</param>
    /// <param name="IsTestProject">Whether it is a test project.</param>
    /// <param name="TargetFrameworks">The frameworks it targets, in the order it lists them; empty when MSBuild did not say.</param>
    /// <param name="IsPackable">Whether <c>dotnet pack</c> makes a package of it.</param>
    public record Project(
        FilePath ProjectPath,
        string AssemblyName,
        bool IsTestProject,
        ImmutableArray<string> TargetFrameworks = default,
        bool IsPackable = false
    )
    {
        /// <summary>The frameworks it targets, never default.</summary>
        public ImmutableArray<string> Frameworks => TargetFrameworks.IsDefault ? [] : TargetFrameworks;
    }

    // Skipped only without a solution, when the modules that read it are skipped too: a module whose required dependency was skipped is
    // skipped as well, so skipping this one in Solution mode once skipped the whole test run (and coverage) with the pipeline still green.
    /// <inheritdoc />
    protected override void Configure(ModuleConfigurationBuilder module) =>
        module.WithSkipWhen(_ => SkipDecision.When(settings is null, "No solution was provided"));

    /// <inheritdoc />
    protected override async Task<ImmutableList<Project>> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        var solution = settings.Solution;
        var serializer = SolutionSerializers.GetSerializerByMoniker(solution)
         ?? throw new InvalidOperationException($"Not a solution file: {solution}");
        var model = await serializer.OpenAsync(solution, cancellationToken);
        var solutionDirectory = solution.Folder!;
        var projectPaths = model.SolutionProjects.Select(project => new FilePath(Path.GetFullPath(solutionDirectory.GetFile(project.FilePath).Path))).ToArray();

        var workDirectory = ( sharedSettings.TempDirectory / "solution-projects" ).EnsureExists();
        var infoTargets = workDirectory.GetFile("project-info.targets");
        await File.WriteAllTextAsync(infoTargets.Path, InfoTargetsContent, cancellationToken);

        var outer = await EvaluateAsync(context, workDirectory.GetFile("outer.proj"), infoTargets, projectPaths.Select(path => (path, (string?)null)), cancellationToken);
        var inner = await EvaluateAsync(
            context,
            workDirectory.GetFile("inner.proj"),
            infoTargets,
            outer
               .Where(pair => !IsTrue(pair.Value.IsTestProject) && pair.Value.FirstTargetFramework is { })
               .Select(pair => (new FilePath(pair.Key), pair.Value.FirstTargetFramework)),
            cancellationToken
        );

        return
        [
            .. projectPaths
              .Select(path =>
                   {
                       var info = inner.GetValueOrDefault(path.Path) ?? outer.GetValueOrDefault(path.Path);
                       return new Project(
                           path,
                           info?.AssemblyName is { Length: > 0 } assemblyName ? assemblyName : path.NameWithoutExtension,
                           IsTrue(info?.IsTestProject),
                           SplitFrameworks(info?.Frameworks),
                           IsTrue(info?.IsPackable)
                       );
                   }
               )
              .OrderBy(project => project.ProjectPath.Path, StringComparer.Ordinal),
        ];
    }

    private static bool IsTrue(string? value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static ImmutableArray<string> SplitFrameworks(string? frameworks) =>
        frameworks is { Length: > 0 } ? [.. frameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)] : [];

    /// <summary>Evaluates the projects, each with its target framework when one is given, in one MSBuild process.</summary>
    /// <returns>What each project said, by its full path; a project without the common targets (no SDK) is left out.</returns>
    private static async Task<Dictionary<string, ProjectInfo>> EvaluateAsync(
        IModuleContext context,
        FilePath collector,
        FilePath infoTargets,
        IEnumerable<(FilePath Path, string? TargetFramework)> projects,
        CancellationToken cancellationToken
    )
    {
        var output = await MSBuildEvaluation.CollectAsync(context, collector, infoTargets, InfoTarget, InfoItem, [.. projects], Attempts, cancellationToken);
        return output is null ? [with(StringComparer.OrdinalIgnoreCase)] : Parse(output);
    }

    /// <summary>Reads the items <c>-getTargetResult</c> prints as JSON.</summary>
    internal static Dictionary<string, ProjectInfo> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var results = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase);
        if (!document.RootElement.TryGetProperty("TargetResults", out var targetResults)
         || !targetResults.TryGetProperty(MSBuildEvaluation.CollectTarget, out var collect)
         || !collect.TryGetProperty("Items", out var items))
        {
            return results;
        }

        foreach (var item in items.EnumerateArray())
        {
            var path = Get(item, "Identity");
            if (path is not { Length: > 0 }) continue;

            var frameworks = Get(item, "TargetFrameworks");
            var framework = Get(item, "TargetFramework");
            var all = SplitFrameworks(frameworks is { Length: > 0 } ? frameworks : framework);
            results[Path.GetFullPath(path)] = new(
                Get(item, "AssemblyName"),
                Get(item, "IsTestProject"),
                // Only the outer build of a multi-targeted project lists its frameworks without one chosen.
                framework is { Length: > 0 } || frameworks is not { Length: > 0 } ? null : all.FirstOrDefault(),
                string.Join(';', all.AsSpan()),
                Get(item, "IsPackable")
            );
        }

        return results;

        static string? Get(JsonElement item, string name) => item.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    private const string InfoTargetsContent = $"""
        <Project>
          <Target Name="{InfoTarget}" Returns="@({InfoItem})">
            <ItemGroup>
              <{InfoItem} Include="$(MSBuildProjectFullPath)"
                                         AssemblyName="$(AssemblyName)"
                                         IsTestProject="$(IsTestProject)"
                                         IsPackable="$(IsPackable)"
                                         TargetFramework="$(TargetFramework)"
                                         TargetFrameworks="$(TargetFrameworks)" />
            </ItemGroup>
          </Target>
        </Project>
        """;

    /// <summary>What MSBuild said about a project.</summary>
    /// <param name="AssemblyName">Its assembly name.</param>
    /// <param name="IsTestProject">Its <c>IsTestProject</c> property.</param>
    /// <param name="FirstTargetFramework">The first of its target frameworks when it is multi-targeted and none was chosen.</param>
    /// <param name="Frameworks">Every framework it targets, separated by <c>;</c>.</param>
    /// <param name="IsPackable">Its <c>IsPackable</c> property.</param>
    internal record ProjectInfo(string? AssemblyName, string? IsTestProject, string? FirstTargetFramework, string Frameworks = "", string? IsPackable = null);
}
