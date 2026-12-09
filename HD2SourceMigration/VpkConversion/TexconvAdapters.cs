using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace HD2SourceMigration.VpkConversion;

public sealed record TexconvAdapter(int Index, string Id, string Name);

public static partial class TexconvAdapters
{
	public const string Automatic = "auto";
	public const string Cpu = "cpu";

	// Use the encoder's own numbering. Windows device lists can include different adapters or use a different order.
	public static async Task<IReadOnlyList<TexconvAdapter>> ReadAsync(string executable, CancellationToken cancellationToken = default)
	{
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(TimeSpan.FromSeconds(5));
		var startInfo = new ProcessStartInfo(executable, "--help")
		{
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
		};
		using var process = new Process { StartInfo = startInfo };
		try
		{
			timeout.Token.ThrowIfCancellationRequested();
			if (!process.Start()) return [];
			using var registration = timeout.Token.Register(() =>
			{
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
				catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
			});
			var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
			var error = process.StandardError.ReadToEndAsync(timeout.Token);
			await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
			return Parse(await output.ConfigureAwait(false));
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return []; }
		catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException) { return []; }
	}

	internal static IReadOnlyList<TexconvAdapter> Parse(string output)
	{
		var adapters = new List<TexconvAdapter>();
		foreach (Match match in AdapterLine().Matches(output))
		{
			var vendor = match.Groups[2].Value;
			var device = match.Groups[3].Value;
			// DXGI's software adapter is covered by the separate CPU choice.
			if (vendor.Equals("1414", StringComparison.OrdinalIgnoreCase) && device.Equals("008c", StringComparison.OrdinalIgnoreCase))
				continue;
			if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
				continue;
			var name = match.Groups[4].Value.Trim();
			adapters.Add(new(index, $"{vendor.ToLowerInvariant()}:{device.ToLowerInvariant()}:{name}", name));
		}
		return adapters.OrderBy(adapter => adapter.Index).DistinctBy(adapter => adapter.Id, StringComparer.OrdinalIgnoreCase).ToArray();
	}

	[GeneratedRegex(@"^[ \t]*(\d+):[ \t]+VID:([0-9a-f]{4}),[ \t]+PID:([0-9a-f]{4})[ \t]+-[ \t]+([^\r\n]+)",
		RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex AdapterLine();
}
