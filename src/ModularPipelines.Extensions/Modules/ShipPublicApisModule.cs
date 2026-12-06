using System.ComponentModel;
using Microsoft.Extensions.Logging;
using ModularPipelines.Options;

namespace Rocket.Surgery.ModularPipelines.Extensions.Modules;

/// <summary>
///     On CI, for a release version, brings the API tracking files of the solution up to date with the <c>api-tracking</c> tool
///     (Rocket.Surgery.ApiTracking.Tool, from the MSBuildSdk repository; the same tool hk runs): <c>PublicAPI.*.txt</c> /
///     <c>InternalAPI.*.txt</c> list the current API in the shipped files, and new analyzer rules in <c>AnalyzerReleases.*.md</c> ship
///     under the GitVersion version unless it is tagged. Skipped, with a warning, when the tool isn't installed.
/// </summary>
/// <remarks>Runs before <see cref="BuildSolution" />: the tool builds the solution itself, which must not race that build.</remarks>
/// <param name="settings">The solution and configuration to build.</param>
/// <param name="command">Runs the tool.</param>
[DependsOn<RestoreSolutionModule>]
[DependsOn<GitVersionModule>]
public partial class ShipPublicApisModule(SolutionSettings settings, ICommandContext command) : Module<ShipPublicApisModule.Result?>
{
    /// <summary>The tool's command name.</summary>
    public const string Tool = "api-tracking";

    /// <inheritdoc />
    protected override void Configure(ModuleConfigurationBuilder module) => module.WithSkipWhen(
        _ => SkipDecision.When(!ShouldShip(),
            "Not a release build — skipping public API promotion")
    );

    /// <inheritdoc />
    protected override async Task<Result?> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        var gitVersion = ( await context.GetModule<GitVersionModule>() ).ValueOrDefault;
        if (gitVersion?.IsRelease != true)
        {
            context.Logger.LogInformation("Prerelease — skipping public API ship");
            return null;
        }

        try
        {
            var result = await command.ExecuteCommandLineToolAsync(
                new ApiTrackingToolOptions
                {
                    Tool = Tool,
                    Arguments = Arguments(settings.Solution.Path, gitVersion.MajorMinorPatch, settings.Configuration),
                },
                null,
                cancellationToken
            );
            return new(result);
        }
        catch (Win32Exception)
        {
            LogToolMissing(context.Logger, Tool);
            return null;
        }
    }

    /// <summary>The tool's arguments: the solution, the version rules ship under, and the build configuration.</summary>
    internal static string[] Arguments(string solution, string? version, string configuration) =>
    [
        solution,
        .. version is { Length: > 0 } ? (string[])["--release-version", version] : [],
        "--build-arg=--configuration",
        $"--build-arg={configuration}",
    ];

    private static bool ShouldShip() =>
        Environment.GetEnvironmentVariable("CI") is not null ||
        Environment.GetEnvironmentVariable("GITHUB_ACTIONS") is not null;

    /// <summary>What the tool did.</summary>
    /// <param name="CommandResult">The result of the <c>api-tracking</c> run; its output lists each file it updated.</param>
    public record Result(CommandResult CommandResult);

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "{Tool} (Rocket.Surgery.ApiTracking.Tool) isn't installed — skipping public API ship")]
    private static partial void LogToolMissing(ILogger logger, string tool);
}

/// <summary>The command line options for the <c>api-tracking</c> tool.</summary>
[ExcludeFromCodeCoverage]
public record ApiTrackingToolOptions : CommandLineToolOptions;
