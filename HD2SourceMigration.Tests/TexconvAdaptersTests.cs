using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.Tests;

public sealed class TexconvAdaptersTests
{
	[Fact]
	public void AdapterIdsRemainStableWhenTexconvChangesTheDeviceOrder()
	{
		const string listing = """
		    <adapter>:
		       0: VID:1002, PID:13C0 - AMD Radeon(TM) Graphics
		       1: VID:10DE, PID:2B85 - NVIDIA GeForce RTX 5090
		       2: VID:10DE, PID:2B85 - NVIDIA GeForce RTX 5090
		       3: VID:1414, PID:008C - Microsoft Basic Render Driver
		    """;
		var adapters = TexconvAdapters.Parse(listing);
		Assert.Equal(2, adapters.Count);
		var selected = adapters[1];
		Assert.Equal(1, selected.Index);
		Assert.Equal("NVIDIA GeForce RTX 5090", selected.Name);

		var reordered = TexconvAdapters.Parse("6: VID:10de, PID:2b85 - NVIDIA GeForce RTX 5090");
		var sameAdapter = Assert.Single(reordered);
		Assert.Equal(6, sameAdapter.Index);
		Assert.Equal(selected.Id, sameAdapter.Id);
	}
}
