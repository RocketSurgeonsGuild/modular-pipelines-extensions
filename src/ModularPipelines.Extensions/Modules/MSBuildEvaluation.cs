using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using ModularPipelines.Exceptions;
using ModularPipelines.Options;

namespace Rocket.Surgery.ModularPipelines.Extensions.Modules;

/// <summary>
///     Runs a target in many projects in one MSBuild process: a generated project calls the target in each of them, with the target
///     imported through <c>CustomAfterMicrosoftCommonTargets</c> and <c>CustomAfterMicrosoftCommonCrossTargetingTargets</c>, and
///     <c>-getTargetResult</c> prints the items it returns as JSON.
/// </summary>
internal static partial class MSBuildEvaluation
{
    /// <summary>The target of the generated project, whose result <see cref="CollectAsync" /> returns.</summary>
    public const string CollectTarget = "Collect";

    /// <summary>Runs <paramref name="target" /> in each project, each with its target framework when one is given.</summary>
    /// <param name="context">The module context, for the dotnet tool and the logger.</param>
    /// <param name="collector">Where to write the generated project.</param>
    /// <param name="targetsFile">The file that declares <paramref name="target" />.</param>
    /// <param name="target">The target to run in each project.</param>
    /// <param name="returnItem">The item <paramref name="target" /> returns.</param>
    /// <param name="projects">The projects, each with the target framework to evaluate it for, or none for its outer build.</param>
    /// <param name="attempts">How many times to run MSBuild before giving up.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <param name="failureLevel">How to log the last failure, for a caller that has another way to go on.</param>
    /// <returns>What <c>-getTargetResult</c> printed, or <see langword="null" /> when there were no projects.</returns>
    public static async Task<string?> CollectAsync(
        IModuleContext context,
        FilePath collector,
        FilePath targetsFile,
        string target,
        string returnItem,
        IReadOnlyCollection<(FilePath Path, string? TargetFramework)> projects,
        int attempts,
        CancellationToken cancellationToken,
        LogLevel failureLevel = LogLevel.Error
    )
    {
        if (projects.Count == 0) return null;

        var targets = Escape(targetsFile.Path);
        var document = new XDocument(
            new XElement(
                "Project",
                new XElement(
                    "ItemGroup",
                    projects.Select(project => new XElement(
                                        "_RocketSurgeryProject",
                                        new XAttribute("Include", Escape(project.Path.Path)),
                                        project.TargetFramework is { } framework ? new XAttribute("AdditionalProperties", $"TargetFramework={Escape(framework)}") : null
                                    )
                    )
                ),
                new XElement(
                    "Target",
                    new XAttribute("Name", CollectTarget),
                    new XAttribute("Returns", $"@({returnItem})"),
                    new XElement(
                        "MSBuild",
                        new XAttribute("Projects", "@(_RocketSurgeryProject)"),
                        new XAttribute("Targets", target),
                        new XAttribute("BuildInParallel", "true"),
                        // A project that does not import the common targets (no SDK) has no such target.
                        new XAttribute("SkipNonexistentTargets", "true"),
                        new XAttribute("Properties", $"CustomAfterMicrosoftCommonTargets={targets};CustomAfterMicrosoftCommonCrossTargetingTargets={targets}"),
                        new XElement("Output", new XAttribute("TaskParameter", "TargetOutputs"), new XAttribute("ItemName", returnItem))
                    )
                )
            )
        );
        await File.WriteAllTextAsync(collector.Path, document.ToString(), cancellationToken);

        // Evaluating alongside the build now and then fails on a locked file; one more attempt gets past it, and the output of a failure
        // is logged, since the command itself runs silently.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var result = await context.Tools.DotNet.MsbuildAsync(
                    new() { Arguments = [collector.Path, $"-getTargetResult:{CollectTarget}", "-maxCpuCount", "-nodeReuse:false", "-nologo"] },
                    new() { Logging = CommandLoggingOptions.Silent },
                    cancellationToken
                );
                return result.StandardOutput;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var output = FailureOutput(ex);
                if (attempt >= attempts)
                {
                    LogEvaluationFailed(context.Logger, failureLevel, projects.Count, attempt, output);
                    throw;
                }

                LogEvaluationRetrying(context.Logger, projects.Count, output);
            }
        }
    }

    /// <summary>What a failed command printed, or the exception's message.</summary>
    public static string FailureOutput(Exception exception) =>
        exception is CommandException { Result: { } failed }
            ? string.Join(Environment.NewLine, new[] { failed.StandardOutput, failed.StandardError }.Where(z => !string.IsNullOrWhiteSpace(z)))
            : exception.Message;

    /// <summary>Escapes the characters MSBuild treats as special in an item or property value.</summary>
    public static string Escape(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (character is '%' or '$' or '@' or '\'' or ';' or '?' or '*')
            {
                builder.Append('%').Append(( (int)character ).ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    [LoggerMessage(LogLevel.Warning, "Evaluating {Count} projects failed, trying once more:\n{Output}")]
    private static partial void LogEvaluationRetrying(ILogger logger, int count, string output);

    [LoggerMessage("Evaluating {Count} projects failed after {Attempts} attempts:\n{Output}")]
    private static partial void LogEvaluationFailed(ILogger logger, LogLevel level, int count, int attempts, string output);
}
