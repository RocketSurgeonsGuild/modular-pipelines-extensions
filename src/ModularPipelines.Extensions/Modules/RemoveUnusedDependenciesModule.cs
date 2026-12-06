using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ModularPipelines.Options;

namespace Rocket.Surgery.ModularPipelines.Extensions.Modules;

/// <summary>
///     Removes <c>PackageVersion</c> entries nothing uses, and <c>PackageReference</c> entries in a project file that only repeat a
///     <c>GlobalPackageReference</c>. On by default for local builds (<c>RemoveUnusedDependencies: false</c> turns it off,
///     <c>RemoveUnusedDependencies: report</c> only logs what it would remove); it never runs on CI.
/// </summary>
/// <remarks>
///     <para>
///         What a project uses comes from MSBuild, not from reading its files: every project in the repository, and every file-based app,
///         is evaluated, so a package that an SDK (<c>Rocket.Surgery.Sdk</c>, <c>Joinery.Dovetail.Sdk</c>, Chirograph) or an import adds
///         counts, as does one a framework-conditioned item group adds, since each framework of a multi-targeted project is evaluated
///         too. The <c>project.assets.json</c> restore wrote adds the packages a target adds, and, where
///         <c>CentralPackageTransitivePinningEnabled</c> is on, every package restore resolved, since a version may only pin a transitive
///         package.
///     </para>
///     <para>
///         A package is also kept when an MSBuild file names it outside its own <c>PackageVersion</c> (a reference in a package's own
///         <c>build</c> files or in a project that could not be evaluated, or build logic that reads the pin, as an SDK that ships the
///         repository's versions does), a file-based app names it in <c>#:package</c>, C# source names it in a string (a test that scaffolds
///         a project with the repository's versions), or <c>KeepPackageVersions</c> lists it.
///     </para>
///     <para>
///         Only the files that declare a <c>PackageVersion</c> for an evaluated project are edited, so the props a package ships to its
///         consumers are left alone. When a project cannot be evaluated, the files that may pin its packages are left alone too. Only
///         the removed lines change: the rest of each file, its byte-order mark and line endings included, stays as it was.
///     </para>
/// </remarks>
/// <param name="sharedSettings">Where the repository is and which files to scan.</param>
/// <param name="configuration">The pipeline configuration.</param>
[DependsOn<RestoreSolutionModule>(Optional = true)]
public partial class RemoveUnusedDependenciesModule(SharedSettings sharedSettings, IConfiguration configuration) : Module<RemoveUnusedDependenciesModule.Result>
{
    private const string SettingName = "RemoveUnusedDependencies";

    /// <summary>What the module does.</summary>
    internal enum CleanupMode
    {
        /// <summary>Nothing.</summary>
        Off,
        /// <summary>Removes the entries.</summary>
        Remove,
        /// <summary>Logs the entries it would remove.</summary>
        Report,
    }

    /// <summary>Reads <c>RemoveUnusedDependencies</c>: <c>false</c> (or <c>off</c>), <c>report</c>, or anything else to remove.</summary>
    internal static CleanupMode ReadMode(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "FALSE" or "OFF" or "NO" or "0" => CleanupMode.Off,
        "REPORT" or "DRYRUN" or "DRY-RUN" => CleanupMode.Report,
        _ => CleanupMode.Remove,
    };

    private CleanupMode Mode => ReadMode(configuration[SettingName]);

    // Read from configuration, which holds the environment variables, so a test can say it is not on CI.
    private bool IsOnCI => !string.IsNullOrEmpty(configuration["CI"]) || !string.IsNullOrEmpty(configuration["GITHUB_ACTIONS"]);

    /// <summary>
    ///     Package ids (<c>*</c> and <c>?</c> wildcards) whose <c>PackageVersion</c> is kept even when nothing seems to use it. Read
    ///     from the <c>KeepPackageVersions</c> list.
    /// </summary>
    private ImmutableArray<string> KeepPackageVersions =>
        [.. configuration.GetSection(nameof(KeepPackageVersions)).GetChildren().Select(z => z.Value).OfType<string>().Where(z => z.Length > 0)];

    /// <inheritdoc />
    protected override void Configure(ModuleConfigurationBuilder module) => module.WithSkipWhen(
        _ => Mode == CleanupMode.Off
            ? SkipDecision.Skip($"Turned off with {SettingName}: false")
            : SkipDecision.When(IsOnCI, "Only runs on local builds")
    );

    /// <inheritdoc />
    protected override async Task<Result> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        var mode = Mode;
        var root = sharedSettings.RootDirectory.Path;
        var matcher = await sharedSettings.GetMatcher(
            m => m
                .AddInclude("**/*.csproj")
                .AddInclude("**/*.fsproj")
                .AddInclude("**/*.vbproj")
                .AddInclude("**/*.props")
                .AddInclude("**/*.targets")
                .AddInclude("**/*.cs"),
            cancellationToken
        );
        var files = sharedSettings.RootDirectory.GetFiles(f => matcher(f.Path)).Select(f => f.Path).Order(StringComparer.Ordinal).ToImmutableArray();
        var projectFiles = files.Where(IsProjectFile).ToImmutableArray();

        // The packages MSBuild files name and file-based apps reference, which also count when their projects cannot be evaluated.
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Where(file => !IsCode(file)))
        {
            if (TryLoad(file) is { } document) referenced.UnionWith(PackageUsage.Mentions(document));
        }

        var apps = new List<string>();
        var sources = new List<string>();
        foreach (var file in files.Where(IsCode))
        {
            var text = await File.ReadAllTextAsync(file, cancellationToken);
            sources.Add(text);
            if (PackageUsage.ReadFileBasedApp(text) is not { } app) continue;

            apps.Add(file);
            foreach (var package in app.Packages) referenced.Add(package);
        }

        LogFound(context.Logger, projectFiles.Length, apps.Count);

        var (evaluations, failed) = await EvaluateAsync(context, projectFiles, apps, cancellationToken);
        var assets = new Dictionary<string, AssetsPackages?>(StringComparer.OrdinalIgnoreCase);
        var used = PackageUsage.Used(evaluations, file => assets.TryGetValue(file, out var read) ? read : assets[file] = ReadAssets(file)).Union(referenced);

        var keep = KeepPackageVersions;
        var decided = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool IsUsed(string id) => decided.TryGetValue(id, out var isUsed)
            ? isUsed
            : decided[id] = used.Contains(id) || PackageUsage.MatchesAny(keep, id) || sources.Exists(source => PackageUsage.MentionsQuoted(source, id));

        var unsafeFiles = PackageUsage.UnsafeVersionFiles(evaluations, failed, project => PackageUsage.NearestPackagesProps(project, root));
        foreach (var file in unsafeFiles.Where(File.Exists).Select(Relative).Order(StringComparer.Ordinal))
        {
            LogLeavingFile(context.Logger, file);
        }

        var edits = new Dictionary<string, EditableFile?>(StringComparer.OrdinalIgnoreCase);
        var removed = 0;

        // PackageVersion entries, only in the repository's own files that declare one for an evaluated project.
        var versionFiles = evaluations
                          .SelectMany(evaluation => evaluation.Items)
                          .Where(item => item.Kind == PackageItemKind.PackageVersion)
                          .Select(item => item.DefiningFile)
                          .OfType<string>()
                          .Distinct(StringComparer.OrdinalIgnoreCase)
                          .Where(file => matcher(file) && File.Exists(file) && !unsafeFiles.Contains(file))
                          .Order(StringComparer.Ordinal);
        foreach (var file in versionFiles)
        {
            if (Edit(file) is not { } edit) continue;

            var relative = Relative(file);
            foreach (var (element, id) in PackageUsage.UnusedVersions(edit.Document, IsUsed))
            {
                LogUnusedPackageVersion(context.Logger, id, relative);
                edit.Removals.Add(element);
                removed++;
            }
        }

        // PackageReference entries in a project file that a GlobalPackageReference already covers.
        foreach (var project in evaluations.Where(evaluation => IsProjectFile(evaluation.Project)).GroupBy(evaluation => evaluation.Project, StringComparer.OrdinalIgnoreCase))
        {
            var globals = PackageUsage.GlobalReferences(project);
            if (globals.Count == 0 || !matcher(project.Key) || Edit(project.Key) is not { } edit) continue;

            var relative = Relative(project.Key);
            foreach (var (element, id) in PackageUsage.RepeatedGlobalReferences(edit.Document, globals))
            {
                LogRepeatedPackageReference(context.Logger, id, relative);
                edit.Removals.Add(element);
                removed++;
            }
        }

        if (mode == CleanupMode.Remove)
        {
            foreach (var edit in edits.Values.OfType<EditableFile>().Where(edit => edit.Removals.Count > 0))
            {
                await edit.SaveAsync(cancellationToken);
            }
        }

        var evaluated = evaluations.Select(evaluation => evaluation.Project).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        LogRemoved(context.Logger, removed, mode == CleanupMode.Report ? "would be removed" : "removed", evaluated);
        return new(removed, files.Length);

        EditableFile? Edit(string file) => edits.TryGetValue(file, out var edit) ? edit : edits[file] = EditableFile.TryRead(file);

        string Relative(string file) => Path.GetRelativePath(root, file);
    }

    /// <summary>
    ///     Evaluates the projects (and each framework of a multi-targeted one) in one MSBuild process, one at a time when that fails, to
    ///     tell which cannot be evaluated, and each file-based app on its own.
    /// </summary>
    private async Task<(ImmutableArray<PackageEvaluation> Evaluations, ImmutableArray<string> Failed)> EvaluateAsync(
        IModuleContext context,
        ImmutableArray<string> projects,
        IReadOnlyList<string> apps,
        CancellationToken cancellationToken
    )
    {
        var workDirectory = ( sharedSettings.TempDirectory / "unused-dependencies" ).EnsureExists();
        var infoTargets = workDirectory.GetFile("package-info.targets");
        await File.WriteAllTextAsync(infoTargets.Path, PackageUsage.InfoTargetsContent, cancellationToken);

        var failed = new ConcurrentBag<string>();
        var outer = await EvaluateProjectsAsync(context, workDirectory.GetFile("outer.proj"), infoTargets, [.. projects.Select(path => (path, (string?)null))], failed, cancellationToken);
        var inner = await EvaluateProjectsAsync(context, workDirectory.GetFile("inner.proj"), infoTargets, Frameworks(outer), failed, cancellationToken);

        var appOuter = await EvaluateEachAsync(context, [.. apps.Select(path => (path, (string?)null))], isApp: true, failed, cancellationToken);
        var appInner = await EvaluateEachAsync(context, Frameworks(appOuter), isApp: true, failed, cancellationToken);

        return ([.. outer, .. inner, .. appOuter, .. appInner], [.. failed.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)]);

        // Each framework of a multi-targeted project: its outer build leaves out the items conditioned on one.
        static ImmutableArray<(string Path, string? TargetFramework)> Frameworks(ImmutableArray<PackageEvaluation> evaluations) =>
            [
                .. evaluations
                  .Where(evaluation => evaluation.IsMultiTargetedOuterBuild)
                  .SelectMany(evaluation => evaluation.TargetFrameworks.Select(framework => (evaluation.Project, (string?)framework))),
            ];
    }

    private static async Task<ImmutableArray<PackageEvaluation>> EvaluateProjectsAsync(
        IModuleContext context,
        FilePath collector,
        FilePath infoTargets,
        ImmutableArray<(string Path, string? TargetFramework)> projects,
        ConcurrentBag<string> failed,
        CancellationToken cancellationToken
    )
    {
        if (projects.IsEmpty) return [];

        try
        {
            var output = await MSBuildEvaluation.CollectAsync(
                context,
                collector,
                infoTargets,
                PackageUsage.InfoTarget,
                PackageUsage.InfoItem,
                [.. projects.Select(project => (new FilePath(project.Path), project.TargetFramework))],
                attempts: 1,
                cancellationToken,
                LogLevel.Debug
            );
            return output is null ? [] : PackageUsage.ParseTargetResult(output);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // One project that cannot be loaded fails them all; one at a time tells which.
            LogEvaluatingOneAtATime(context.Logger, projects.Length);
            return await EvaluateEachAsync(context, projects, isApp: false, failed, cancellationToken);
        }
    }

    private static async Task<ImmutableArray<PackageEvaluation>> EvaluateEachAsync(
        IModuleContext context,
        ImmutableArray<(string Path, string? TargetFramework)> projects,
        bool isApp,
        ConcurrentBag<string> failed,
        CancellationToken cancellationToken
    )
    {
        var results = new ConcurrentBag<PackageEvaluation>();
        await Parallel.ForEachAsync(
            projects,
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = cancellationToken },
            async (project, token) =>
            {
                string[] arguments =
                [
                    .. PackageUsage.GetItemArguments,
                    .. project.TargetFramework is { } framework ? [$"-p:TargetFramework={framework}"] : Array.Empty<string>(),
                    "-nologo",
                ];
                try
                {
                    // dotnet msbuild cannot open a file-based app; dotnet build evaluates one, and -getItem stops it at evaluation.
                    var result = isApp
                        ? await context.Tools.DotNet.BuildAsync(
                            new() { ProjectSolution = project.Path, Arguments = arguments },
                            new() { Logging = CommandLoggingOptions.Silent },
                            token
                        )
                        : await context.Tools.DotNet.MsbuildAsync(
                            new() { Arguments = [project.Path, .. arguments] },
                            new() { Logging = CommandLoggingOptions.Silent },
                            token
                        );
                    results.Add(PackageUsage.ParseItems(result.StandardOutput, project.Path, project.TargetFramework));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed.Add(project.Path);
                    LogCouldNotEvaluate(context.Logger, project.Path, MSBuildEvaluation.FailureOutput(ex));
                }
            }
        );
        return [.. results];
    }

    private static AssetsPackages? ReadAssets(string file)
    {
        try
        {
            return File.Exists(file) ? PackageUsage.ParseAssets(File.ReadAllText(file)) : null;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static bool IsCode(string file) => file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    private static bool IsProjectFile(string file) =>
        file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
     || file.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
     || file.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);

    private static XDocument? TryLoad(string file)
    {
        try
        {
            return XDocument.Load(file, LoadOptions.PreserveWhitespace);
        }
        catch (Exception ex) when (ex is XmlException or IOException)
        {
            return null;
        }
    }

    /// <summary>A file the module may remove entries from: its text, the document parsed from it, and the elements to remove.</summary>
    private sealed class EditableFile(string path, string text, bool hasByteOrderMark, XDocument document)
    {
        public XDocument Document { get; } = document;
        public HashSet<XElement> Removals { get; } = [];

        public static EditableFile? TryRead(string path)
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                // A UTF-16 file is left alone rather than written back as UTF-8.
                if (bytes is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..]) return null;

                var hasByteOrderMark = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
                var text = new UTF8Encoding(false).GetString(hasByteOrderMark ? bytes[Encoding.UTF8.Preamble.Length..] : bytes);
                return new(path, text, hasByteOrderMark, XmlTextEdits.Parse(text));
            }
            catch (Exception ex) when (ex is XmlException or IOException)
            {
                return null;
            }
        }

        /// <summary>Writes the text without the removed elements, every other character as it was, with the byte-order mark it had.</summary>
        public Task SaveAsync(CancellationToken cancellationToken) =>
            File.WriteAllTextAsync(path, XmlTextEdits.RemoveElements(text, Removals), new UTF8Encoding(hasByteOrderMark), cancellationToken);
    }

    /// <summary>What the module removed.</summary>
    /// <param name="EntriesRemoved">How many entries were removed, or would be in <c>report</c> mode.</param>
    /// <param name="FilesScanned">How many files were scanned.</param>
    public record Result(int EntriesRemoved, int FilesScanned);

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Unused PackageVersion: {Package} in {File}")]
    private static partial void LogUnusedPackageVersion(ILogger logger, string package, string file);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "PackageReference a GlobalPackageReference covers: {Package} in {File}")]
    private static partial void LogRepeatedPackageReference(ILogger logger, string package, string file);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Evaluating {Projects} projects and {Apps} file-based apps")]
    private static partial void LogFound(ILogger logger, int projects, int apps);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "{Count} unused or repeated entries {Outcome}, across {Projects} evaluated projects")]
    private static partial void LogRemoved(ILogger logger, int count, string outcome, int projects);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "Could not evaluate {Project}; the package versions it may use are kept:\n{Output}")]
    private static partial void LogCouldNotEvaluate(ILogger logger, string project, string output);

    [LoggerMessage(EventId = 7, Level = LogLevel.Information, Message = "Leaving {File} alone: a project it may pin packages for could not be evaluated")]
    private static partial void LogLeavingFile(ILogger logger, string file);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "Evaluating {Count} projects together failed; evaluating them one at a time")]
    private static partial void LogEvaluatingOneAtATime(ILogger logger, int count);
}
