using Rocket.Surgery.ModularPipelines.Extensions.Modules;

namespace Rocket.Surgery.ModularPipelines.Extensions.Tests;

public class ShipPublicApisTests
{
    [Test]
    public async Task Passes_the_solution_version_and_configuration_to_the_tool()
    {
        var arguments = ShipPublicApisModule.Arguments("/repo/My.slnx", "1.2.3", "Release");

        await Assert.That(arguments).IsEquivalentTo(["/repo/My.slnx", "--release-version", "1.2.3", "--build-arg=--configuration", "--build-arg=Release"]);
    }

    [Test]
    public async Task Leaves_the_version_to_the_tool_when_there_is_none()
    {
        var arguments = ShipPublicApisModule.Arguments("/repo/My.slnx", null, "Debug");

        await Assert.That(arguments).IsEquivalentTo(["/repo/My.slnx", "--build-arg=--configuration", "--build-arg=Debug"]);
    }
}
