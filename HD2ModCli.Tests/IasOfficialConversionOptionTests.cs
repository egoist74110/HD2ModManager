using Xunit;

namespace HD2ModCli.Tests;

public sealed class IasOfficialConversionOptionTests
{
	[Fact]
	public void Convert2AcceptsRigClientOutputAndManagerRoot()
	{
		var invocation = CliArgumentParser.Parse(["ias", "convert2", "model.zip", "--rig", "rig.zip", "--client", "C:/IAS",
			"--output", "out.zip", "--manager-root", "C:/manager"]);

		Assert.Equal(["ias", "convert2", "model.zip"], invocation.Command);
		Assert.Equal("rig.zip", invocation.Options.IasRig);
		Assert.Equal("C:/IAS", invocation.Options.IasClient);
		Assert.Equal("out.zip", invocation.Options.Output);
	}

	[Fact]
	public void Inspect2TakesSeveralPathsAndNoRig()
	{
		var invocation = CliArgumentParser.Parse(["ias", "inspect2", "a.zip", "b.zip", "--client", "C:/IAS"]);
		Assert.Equal(["ias", "inspect2", "a.zip", "b.zip"], invocation.Command);

		var error = Assert.Throws<CliUserException>(() => CliArgumentParser.Parse(["ias", "inspect2", "a.zip", "--rig", "rig.zip"]));
		Assert.Equal("CommandOptionNotSupported", error.Code);
	}

	[Fact]
	public void RigAndClientAreRejectedOnOtherCommands()
	{
		Assert.Throws<CliUserException>(() => CliArgumentParser.Parse(["ias", "list", "--rig", "rig.zip"]));
		Assert.Throws<CliUserException>(() => CliArgumentParser.Parse(["ias", "pack", "source", "m.pmx.zip", "--client", "C:/IAS"]));
	}

	[Fact]
	public async Task Convert2RejectsAMissingOutputBeforeLookingForAnything()
	{
		var invocation = CliArgumentParser.Parse(["ias", "convert2", "model.zip"]);
		var error = await Assert.ThrowsAsync<CliUserException>(() => CliIasOfficial.RunAsync("convert2", invocation));
		Assert.Equal("IasArguments", error.Code);
	}
}
