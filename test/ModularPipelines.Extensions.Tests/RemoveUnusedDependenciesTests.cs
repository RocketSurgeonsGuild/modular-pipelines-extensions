using System.Collections.Immutable;
using System.Xml.Linq;
using Joinery.Dovetail.Joints;
using Microsoft.Extensions.Configuration;
using Rocket.Surgery.ModularPipelines.Extensions.Joints;
using Rocket.Surgery.ModularPipelines.Extensions.Modules;

namespace Rocket.Surgery.ModularPipelines.Extensions.Tests;

public class RemoveUnusedDependenciesTests
{
    [Test]
    public async Task Reads_each_projects_packages_and_the_files_that_declare_them_from_the_target_result()
    {
        // The shape `dotnet msbuild -getTargetResult` prints, trimmed to the metadata the module reads.
        const string json = """
            {
              "TargetResults": {
                "Collect": {
                  "Result": "Success",
                  "Items": [
                    { "Identity": "/repo/src/Lib/Lib.csproj", "Kind": "Project", "ProjectAssetsFile": "/repo/src/Lib/obj/project.assets.json", "CentralPackageTransitivePinningEnabled": "true", "TargetFramework": "", "TargetFrameworks": "net10.0;net11.0" },
                    { "Identity": "Direct.Package", "Kind": "PackageReference", "Project": "/repo/src/Lib/Lib.csproj", "DefiningFile": "/repo/src/Lib/Lib.csproj" },
                    { "Identity": "Injected.Package", "Kind": "PackageReference", "Project": "/repo/src/Lib/Lib.csproj", "DefiningFile": "/home/.nuget/packages/some.sdk/1.0.0/Sdk/Sdk.targets" },
                    { "Identity": "Global.Analyzer", "Kind": "GlobalPackageReference", "Project": "/repo/src/Lib/Lib.csproj", "DefiningFile": "/repo/Directory.Packages.props" },
                    { "Identity": "Direct.Package", "Kind": "PackageVersion", "Project": "/repo/src/Lib/Lib.csproj", "DefiningFile": "/repo/Directory.Packages.props" },
                    { "Identity": "/repo/src/App/App.csproj", "Kind": "Project", "ProjectAssetsFile": "", "TargetFramework": "net11.0", "TargetFrameworks": "" }
                  ]
                }
              }
            }
            """;

        var evaluations = PackageUsage.ParseTargetResult(json).ToDictionary(evaluation => evaluation.Project);

        await Assert.That(evaluations.Count).IsEqualTo(2);
        var lib = evaluations["/repo/src/Lib/Lib.csproj"];
        await Assert.That(lib.IsMultiTargetedOuterBuild).IsTrue();
        await Assert.That(lib.TargetFrameworks).IsEquivalentTo(["net10.0", "net11.0"]);
        await Assert.That(lib.AssetsFile).IsEqualTo("/repo/src/Lib/obj/project.assets.json");
        await Assert.That(lib.TransitivePinning).IsTrue();
        await Assert.That(lib.Items).IsEquivalentTo(
            [
                new PackageItem(PackageItemKind.PackageReference, "Direct.Package", "/repo/src/Lib/Lib.csproj"),
                new PackageItem(PackageItemKind.PackageReference, "Injected.Package", "/home/.nuget/packages/some.sdk/1.0.0/Sdk/Sdk.targets"),
                new PackageItem(PackageItemKind.GlobalPackageReference, "Global.Analyzer", "/repo/Directory.Packages.props"),
                new PackageItem(PackageItemKind.PackageVersion, "Direct.Package", "/repo/Directory.Packages.props"),
            ]
        );
        var app = evaluations["/repo/src/App/App.csproj"];
        await Assert.That(app.IsMultiTargetedOuterBuild).IsFalse();
        await Assert.That(app.AssetsFile).IsNull();
        await Assert.That(app.Items).IsEmpty();
    }

    [Test]
    public async Task Reads_one_projects_packages_from_get_item_output()
    {
        // dotnet build prints a line of its own before the JSON now and then.
        const string output = """
            Some line dotnet printed first
            {
              "Properties": { "ProjectAssetsFile": "/apps/obj/project.assets.json", "CentralPackageTransitivePinningEnabled": "", "TargetFramework": "net11.0", "TargetFrameworks": "" },
              "Items": {
                "PackageReference": [
                  { "Identity": "App.Package", "DefiningProjectFullPath": "/repo/tools/app.cs.csproj" },
                  { "Identity": "Joinery.Dovetail", "DefiningProjectFullPath": "/home/.nuget/packages/joinery.dovetail.sdk/0.8.0/Sdk/ImplicitPackageReferences.targets" }
                ],
                "PackageVersion": [ { "Identity": "App.Package", "DefiningProjectFullPath": "/repo/Directory.Packages.props" } ]
              }
            }
            """;

        var evaluation = PackageUsage.ParseItems(output, "/repo/tools/app.cs", null);

        await Assert.That(evaluation.Project).IsEqualTo("/repo/tools/app.cs");
        await Assert.That(evaluation.TargetFramework).IsEqualTo("net11.0");
        await Assert.That(evaluation.TransitivePinning).IsFalse();
        await Assert.That(evaluation.Items.Select(item => (item.Kind, item.Id)))
                   .IsEquivalentTo(
                        [
                            (PackageItemKind.PackageReference, "App.Package"),
                            (PackageItemKind.PackageReference, "Joinery.Dovetail"),
                            (PackageItemKind.PackageVersion, "App.Package"),
                        ]
                    );
    }

    [Test]
    public async Task Reads_the_direct_and_resolved_packages_from_the_assets_file()
    {
        const string json = """
            {
              "version": 3,
              "libraries": {
                "Direct.Package/1.0.0": { "type": "package" },
                "Transitive.Package/2.0.0": { "type": "package" },
                "Some.Project/1.0.0": { "type": "project" }
              },
              "project": {
                "frameworks": {
                  "net10.0": { "dependencies": { "Direct.Package": { "target": "Package" } } },
                  "net11.0": { "dependencies": { "Target.Added": { "target": "Package" } } }
                }
              }
            }
            """;

        var assets = PackageUsage.ParseAssets(json);

        await Assert.That(assets.Direct).IsEquivalentTo(["Direct.Package", "Target.Added"]);
        await Assert.That(assets.Graph).IsEquivalentTo(["Direct.Package", "Transitive.Package"]);
    }

    [Test]
    public async Task Counts_resolved_packages_only_where_transitive_pinning_is_on()
    {
        var assets = new AssetsPackages(["Direct.Package"], ["Direct.Package", "Transitive.Package"]);
        static PackageEvaluation Evaluation(string project, bool pinning) =>
            new(project, "net11.0", [], $"{project}.assets.json", pinning, [new(PackageItemKind.PackageReference, "Referenced.Package", project)]);

        var unpinned = PackageUsage.Used([Evaluation("/repo/a.csproj", false)], _ => assets);
        var pinned = PackageUsage.Used([Evaluation("/repo/a.csproj", true)], _ => assets);

        await Assert.That(unpinned).IsEquivalentTo(["Referenced.Package", "Direct.Package"]);
        await Assert.That(pinned).IsEquivalentTo(["Referenced.Package", "Direct.Package", "Transitive.Package"]);
    }

    [Test]
    [Arguments("#!/usr/bin/env dotnet\n#:sdk Joinery.Dovetail.Sdk\n#:package Sourcy.Git@1.1.1\n#:package Sourcy.DotNet\n\nConsole.WriteLine();", true, "Sourcy.Git,Sourcy.DotNet")]
    [Arguments("// A build script\n#:project ../src/Lib.csproj\nConsole.WriteLine();", true, "")]
    [Arguments("namespace Lib;\npublic class Class1;", false, "")]
    // A test that keeps an app's source in a string is not an app.
    [Arguments("var source = \"\"\"\n#:package Not.An.App\n\"\"\";", false, "")]
    public async Task Reads_a_file_based_apps_directives_from_the_top_of_the_file(string text, bool isApp, string packages)
    {
        var app = PackageUsage.ReadFileBasedApp(text);

        await Assert.That(app is { }).IsEqualTo(isApp);
        await Assert.That(app?.Packages ?? []).IsEquivalentTo(packages.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    [Test]
    public async Task Reads_the_packages_an_msbuild_file_names_outside_its_own_pins()
    {
        var document = XDocument.Parse(
            """
            <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <PropertyGroup>
                <MicrosoftSdk>Named.In.A.Property</MicrosoftSdk>
                <PinnedVersion>@(PackageVersion->WithMetadataValue('Identity', 'Read.By.Build.Logic')->'%(Version)')</PinnedVersion>
              </PropertyGroup>
              <ItemGroup>
                <!-- Only.In.A.Comment -->
                <PackageReference Include="Old.Style" />
                <GlobalPackageReference Include="Global.Analyzer" />
                <PackageReference Include="First;Second" />
                <PackageVersion Include="Only.Pinned" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """
        );

        var mentions = PackageUsage.Mentions(document).ToHashSet(StringComparer.OrdinalIgnoreCase);

        await Assert.That(mentions).Contains("Named.In.A.Property");
        await Assert.That(mentions).Contains("Read.By.Build.Logic");
        await Assert.That(mentions).Contains("Old.Style");
        await Assert.That(mentions).Contains("Global.Analyzer");
        await Assert.That(mentions).Contains("First");
        await Assert.That(mentions).Contains("Second");
        await Assert.That(mentions).DoesNotContain("Only.Pinned");
        await Assert.That(mentions).DoesNotContain("Only.In.A.Comment");
    }

    [Test]
    public async Task Removes_unused_versions_with_their_line_and_an_emptied_item_group()
    {
        const string text = """
            <Project>
              <ItemGroup>
                <PackageVersion Include="Used" Version="1.0.0" />
                <PackageVersion Include="Unused" Version="1.0.0" />
              </ItemGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <PackageVersion Include="Also.Unused" Version="1.0.0" />
              </ItemGroup>
              <ItemGroup>
                <PackageVersion Include="$(FromAProperty)" Version="1.0.0" />
              </ItemGroup>
              <Target Name="Dynamic">
                <ItemGroup>
                  <PackageVersion Include="In.A.Target" Version="1.0.0" />
                </ItemGroup>
              </Target>
            </Project>
            """;
        var document = XmlTextEdits.Parse(text);

        var unused = PackageUsage.UnusedVersions(document, id => id == "Used");
        var result = XmlTextEdits.RemoveElements(text, [.. unused.Select(entry => entry.Element)]);

        await Assert.That(unused.Select(entry => entry.Id)).IsEquivalentTo(["Unused", "Also.Unused"]);
        await Assert.That(result).IsEqualTo(
            """
            <Project>
              <ItemGroup>
                <PackageVersion Include="Used" Version="1.0.0" />
              </ItemGroup>
              <ItemGroup>
                <PackageVersion Include="$(FromAProperty)" Version="1.0.0" />
              </ItemGroup>
              <Target Name="Dynamic">
                <ItemGroup>
                  <PackageVersion Include="In.A.Target" Version="1.0.0" />
                </ItemGroup>
              </Target>
            </Project>
            """
        );
    }

    [Test]
    public async Task Leaves_every_other_character_of_the_file_as_it_was()
    {
        // Item transforms, attributes over several lines, single quotes, an element with children, a blank line between groups of
        // entries, and Windows line endings: an XmlWriter would rewrite all of them.
        string[] lines =
        [
            "<Project>",
            "  <PropertyGroup>",
            "    <Pinned>@(PackageVersion->WithMetadataValue('Identity', 'Kept')->'%(Version)')</Pinned>",
            "  </PropertyGroup>",
            "  <ItemGroup>",
            "    <PackageVersion Include='Kept'",
            "                    Version='1.0.0'/>",
            "",
            "    <PackageVersion Include=\"Unused\">",
            "      <Version>2.0.0</Version>",
            "    </PackageVersion>",
            "    <PackageVersion Include=\"Also.Kept\" Version=\"1.0.0\" Condition=\"'$(X)' != '' and '$(Y)' > '1'\" />",
            "  </ItemGroup>",
            "</Project>",
            "",
        ];
        var text = string.Join("\r\n", lines);
        var document = XmlTextEdits.Parse(text);

        var result = XmlTextEdits.RemoveElements(text, [.. PackageUsage.UnusedVersions(document, id => id != "Unused").Select(entry => entry.Element)]);

        await Assert.That(result).IsEqualTo(text.Replace("\r\n    <PackageVersion Include=\"Unused\">\r\n      <Version>2.0.0</Version>\r\n    </PackageVersion>", ""));
    }

    [Test]
    public async Task Finds_only_bare_references_a_global_reference_covers()
    {
        var document = XmlTextEdits.Parse(
            """
            <Project>
              <ItemGroup>
                <PackageReference Include="Global.Analyzer" />
                <PackageReference Include="Global.Other" PrivateAssets="none" />
                <PackageReference Include="Not.Global" />
              </ItemGroup>
            </Project>
            """
        );

        var repeated = PackageUsage.RepeatedGlobalReferences(document, ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "Global.Analyzer", "Global.Other"));

        await Assert.That(repeated.Select(entry => entry.Id)).IsEquivalentTo(["Global.Analyzer"]);
    }

    [Test]
    public async Task Counts_a_global_reference_only_when_every_framework_has_it()
    {
        static PackageEvaluation Evaluation(string framework, params string[] globals) =>
            new("/repo/a.csproj", framework, [], null, false, [.. globals.Select(id => new PackageItem(PackageItemKind.GlobalPackageReference, id, "/repo/Directory.Packages.props"))]);

        var globals = PackageUsage.GlobalReferences([Evaluation("net10.0", "Everywhere", "Only.Net10"), Evaluation("net11.0", "Everywhere")]);

        await Assert.That(globals).IsEquivalentTo(["Everywhere"]);
    }

    [Test]
    public async Task Leaves_the_version_files_of_a_project_that_could_not_be_evaluated_alone()
    {
        var root = Directory.CreateTempSubdirectory("rocket-unused-");
        try
        {
            var rootProps = Write(root, "Directory.Packages.props", "<Project />");
            var nestedProps = Write(root, "samples/Directory.Packages.props", "<Project />");
            var samplePins = Write(root, "samples/Pins.props", "<Project />");
            PackageEvaluation Evaluation(string project, params string[] versionFiles) =>
                new(Path.Combine(root.FullName, project), "net11.0", [], null, false, [.. versionFiles.Select(file => new PackageItem(PackageItemKind.PackageVersion, "A", file))]);

            var unsafeFiles = PackageUsage.UnsafeVersionFiles(
                [Evaluation("src/Lib/Lib.csproj", rootProps), Evaluation("samples/Good/Good.csproj", nestedProps, samplePins)],
                [Path.Combine(root.FullName, "samples/Broken/Broken.csproj")],
                project => PackageUsage.NearestPackagesProps(project, root.FullName)
            );

            await Assert.That(unsafeFiles).IsEquivalentTo([nestedProps, samplePins]);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Test]
    [Arguments(null, "Remove")]
    [Arguments("true", "Remove")]
    [Arguments("False", "Off")]
    [Arguments("off", "Off")]
    [Arguments("report", "Report")]
    public async Task Reads_the_mode(string? value, string mode) =>
        await Assert.That(RemoveUnusedDependenciesModule.ReadMode(value).ToString()).IsEqualTo(mode);

    [Test]
    public async Task Matches_paths_relative_to_the_root_even_under_an_excluded_folder()
    {
        // A worktree checkout lives under .claude/, which the matcher leaves out; only the part of the path below the root counts.
        var parent = Directory.CreateTempSubdirectory("rocket-matcher-");
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(parent.FullName, ".claude", "worktrees", "branch"));
            Write(root, ".gitignore", "/artifacts/\n");
            var settings = new SharedSettings(new ConfigurationBuilder().AddInMemoryCollection([new("RootDirectory", root.FullName)]).Build());

            var matcher = await settings.GetMatcher(m => m.AddInclude("**/*.csproj"));

            await Assert.That(matcher(Path.Combine(root.FullName, "src", "Lib", "Lib.csproj"))).IsTrue();
            await Assert.That(matcher("src/Lib/Lib.csproj")).IsTrue();
            await Assert.That(matcher(Path.Combine(root.FullName, "artifacts", "Lib.csproj"))).IsFalse();
            await Assert.That(matcher(Path.Combine(root.FullName, "src", "Lib", "obj", "Lib.csproj"))).IsFalse();
            await Assert.That(matcher(Path.Combine(parent.FullName, "Outside.csproj"))).IsFalse();
        }
        finally
        {
            parent.Delete(true);
        }
    }

    [Test]
    [Arguments("true")]
    [Arguments("report")]
    public async Task Removes_what_nothing_uses_from_a_repository(string mode)
    {
        var root = Directory.CreateTempSubdirectory("rocket-unused-");
        try
        {
            CreateRepository(root);
            var rootProps = Path.Combine(root.FullName, "Directory.Packages.props");
            var brokenProps = Path.Combine(root.FullName, "broken", "Directory.Packages.props");
            var lib = Path.Combine(root.FullName, "src", "Lib", "Lib.csproj");
            var (propsBefore, libBefore, brokenBefore) = (await File.ReadAllTextAsync(rootProps), await File.ReadAllTextAsync(lib), await File.ReadAllTextAsync(brokenProps));

            var builder = Pipeline.CreateBuilder();
            builder.Configuration.AddInMemoryCollection(
                [
                    new("RootDirectory", root.FullName),
                    new("RemoveUnusedDependencies", mode),
                    new("KeepPackageVersions:0", "Kept.*"),
                    // Not on CI, whatever runs the test.
                    new("CI", ""),
                    new("GITHUB_ACTIONS", ""),
                ]
            );
            await using var pipeline = await builder.ConfigureDovetail(
                z => z.ExceptJoint(typeof(ModulesJoint)).ConfigurePipelineBuilder((_, b) => b.AddModule<RemoveUnusedDependenciesModule>())
            );

            var summary = await pipeline.RunAsync();

            var result = summary.GetResult<RemoveUnusedDependenciesModule, RemoveUnusedDependenciesModule.Result>();
            await Assert.That(result.Status).IsEqualTo(ModuleStatus.Succeeded);
            // The unused version, and the reference the global one covers.
            await Assert.That(result.ValueOrDefault!.EntriesRemoved).IsEqualTo(2);
            // The pins of a folder whose project cannot be evaluated are left alone.
            await Assert.That(await File.ReadAllTextAsync(brokenProps)).IsEqualTo(brokenBefore);
            if (mode == "report")
            {
                await Assert.That(await File.ReadAllTextAsync(rootProps)).IsEqualTo(propsBefore);
                await Assert.That(await File.ReadAllTextAsync(lib)).IsEqualTo(libBefore);
                return;
            }

            await Assert.That(await File.ReadAllTextAsync(rootProps)).IsEqualTo(propsBefore.Replace("    <PackageVersion Include=\"Unused.Package\" Version=\"1.0.0\" />\n", ""));
            await Assert.That(await File.ReadAllTextAsync(lib)).IsEqualTo(libBefore.Replace("    <PackageReference Include=\"Global.Analyzer\" />\n", ""));
        }
        finally
        {
            root.Delete(true);
        }
    }

    /// <summary>
    ///     A repository whose versions are used every way the module has to see: a direct reference, one an "SDK" in an ignored folder adds,
    ///     one only a framework of a multi-targeted project adds, one build logic reads the pin of, a file-based app's
    ///     <c>#:package</c>, a test that names a package in a string, and <c>KeepPackageVersions</c>. A folder with a project that cannot be loaded has pins of its own.
    /// </summary>
    private static void CreateRepository(DirectoryInfo root)
    {
        Write(root, ".gitignore", "/sdk/\n");
        Write(
            root,
            "Directory.Packages.props",
            """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <GlobalPackageReference Include="Global.Analyzer" Version="1.0.0" />
              </ItemGroup>
              <ItemGroup>
                <PackageVersion Include="Direct.Package" Version="1.0.0" />
                <PackageVersion Include="Injected.Package" Version="1.0.0" />
                <PackageVersion Include="Framework.Package" Version="1.0.0" />
                <PackageVersion Include="App.Package" Version="1.0.0" />
                <PackageVersion Include="Scaffolded.Package" Version="1.0.0" />
                <PackageVersion Include="Kept.Package" Version="1.0.0" />
                <PackageVersion Include="Mirrored.Package" Version="1.0.0" />
                <PackageVersion Include="Unused.Package" Version="1.0.0" />
              </ItemGroup>
            </Project>

            """
        );
        Write(root, "Directory.Build.targets", """<Project><Import Project="sdk/Sdk.targets" /></Project>""");
        Write(root, "sdk/Sdk.targets", """<Project><ItemGroup><PackageReference Include="Injected.Package" /></ItemGroup></Project>""");
        Write(
            root,
            "src/Lib/Lib.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
              </PropertyGroup>
              <PropertyGroup Condition="'$(TargetFramework)' == 'net11.0'">
                <FrameworkPackage>Framework.Package</FrameworkPackage>
              </PropertyGroup>
              <Target Name="ShipThePin">
                <PropertyGroup>
                  <MirroredVersion>@(PackageVersion->WithMetadataValue('Identity', 'Mirrored.Package')->'%(Version)')</MirroredVersion>
                </PropertyGroup>
              </Target>
              <ItemGroup>
                <PackageReference Include="Direct.Package" />
                <PackageReference Include="Global.Analyzer" />
                <PackageReference Include="$(FrameworkPackage)" Condition="'$(FrameworkPackage)' != ''" />
              </ItemGroup>
            </Project>

            """
        );
        Write(root, "tools/app.cs", "#!/usr/bin/env dotnet\n#:package App.Package\n\nSystem.Console.WriteLine();\n");
        Write(root, "test/Scaffold.cs", "internal static class Scaffold { public const string Package = \"Scaffolded.Package\"; }\n");
        Write(
            root,
            "broken/Directory.Packages.props",
            """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Only.Broken.Uses" Version="1.0.0" />
              </ItemGroup>
            </Project>

            """
        );
        // Evaluated, so the folder's pins are a file the module would edit, but its neighbour cannot be loaded.
        Write(root, "broken/Good/Good.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        Write(root, "broken/Broken/Broken.csproj", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>""");
    }

    private static string Write(DirectoryInfo root, string relativePath, string content)
    {
        var path = Path.Combine(root.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }
}
