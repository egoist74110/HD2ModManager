using Xunit;

namespace HD2ModCli.Tests;

public sealed class IasCarrierOptionTests
{
	[Theory]
	[InlineData("convert")]
	[InlineData("to-standard")]
	public void ConversionCommandsAcceptEitherCarrierOption(string command)
	{
		var helmet = CliArgumentParser.Parse(["ias", command, "character", "--full-body-on-helmet"]).Options;
		Assert.True(helmet.IasFullBodyOnHelmet);
		Assert.False(helmet.IasMergeHelmet);

		var armor = CliArgumentParser.Parse(["ias", command, "character", "--merge-helmet"]).Options;
		Assert.False(armor.IasFullBodyOnHelmet);
		Assert.True(armor.IasMergeHelmet);
	}

	[Theory]
	[InlineData("convert")]
	[InlineData("to-standard")]
	public void ConversionCommandsRejectBothCarrierOptions(string command)
	{
		var error = Assert.Throws<CliUserException>(() =>
			CliArgumentParser.Parse(["ias", command, "character", "--full-body-on-helmet", "--merge-helmet"]));
		Assert.Equal("IasArguments", error.Code);
	}

	[Fact]
	public void OtherCommandsRejectHelmetCarrierOption()
	{
		var error = Assert.Throws<CliUserException>(() => CliArgumentParser.Parse(["ias", "list", "--full-body-on-helmet"]));
		Assert.Equal("IasArguments", error.Code);
	}
}
