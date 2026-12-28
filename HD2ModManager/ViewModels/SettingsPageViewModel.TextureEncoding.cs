using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using HD2ModManager.Services;
using HD2SourceMigration.VpkConversion;
using HD2ModCore.Localization;

namespace HD2ModManager.ViewModels;

public partial class SettingsPageViewModel
{
	public sealed class TextureEncodingOption(string value, string displayName) : BaseViewModel
	{
		private string _displayName = displayName;
		public string Value { get; } = value;
		public string DisplayName
		{
			get => _displayName;
			internal set => SetField(ref _displayName, value);
		}
	}

	private static readonly Lazy<Task<IReadOnlyList<TexconvAdapter>>> TextureAdapters = new(FindTextureAdaptersAsync);
	private TextureEncodingOption? _selectedTextureEncodingOption;

	public ObservableCollection<TextureEncodingOption> TextureEncodingOptions { get; } =
	[
		new(TexconvAdapters.Automatic, L.T("自动")),
		new(TexconvAdapters.Cpu, L.T("CPU（软件编码）")),
	];

	public TextureEncodingOption? SelectedTextureEncodingOption
	{
		get => _selectedTextureEncodingOption;
		set
		{
			if (value is null || ReferenceEquals(value, _selectedTextureEncodingOption)) return;
			SettingsService.SetTextureEncodingDevice(value.Value);
			SetField(ref _selectedTextureEncodingOption, value);
		}
	}

	private void InitializeTextureEncodingOptions()
	{
		var saved = SettingsService.GetTextureEncodingDevice();
		var value = string.IsNullOrWhiteSpace(saved) ? TexconvAdapters.Automatic : saved;
		_selectedTextureEncodingOption = GetOrAddTextureOption(value, value.Split(':', 3).Last());
		if (TextureAdapters.IsValueCreated && TextureAdapters.Value.IsCompletedSuccessfully)
			ApplyTextureAdapters(TextureAdapters.Value.Result);
	}

	internal async Task LoadTextureEncodingDevicesAsync()
	{
		var dispatcher = Application.Current?.Dispatcher;
		var adapters = await TextureAdapters.Value.ConfigureAwait(false);
		if (dispatcher is null || dispatcher.CheckAccess())
			ApplyTextureAdapters(adapters);
		else if (!dispatcher.HasShutdownStarted)
			await dispatcher.InvokeAsync(() => ApplyTextureAdapters(adapters));
	}

	private void ApplyTextureAdapters(IReadOnlyList<TexconvAdapter> adapters)
	{
		var defaultName = adapters.FirstOrDefault(adapter => adapter.Index == 0)?.Name;
		TextureEncodingOptions[0].DisplayName = defaultName is null ? L.T("自动") : L.F($"自动（{defaultName}）");
		foreach (var adapter in adapters)
			GetOrAddTextureOption(adapter.Id, adapter.Name).DisplayName = adapter.Name;

		if (_selectedTextureEncodingOption is { } selected
			&& selected.Value is not (TexconvAdapters.Automatic or TexconvAdapters.Cpu)
			&& !adapters.Any(adapter => adapter.Id.Equals(selected.Value, StringComparison.OrdinalIgnoreCase)))
			selected.DisplayName = L.F($"{selected.Value.Split(':', 3).Last()}（未检测到，使用自动）");
	}

	private TextureEncodingOption GetOrAddTextureOption(string value, string displayName)
	{
		var existing = TextureEncodingOptions.FirstOrDefault(option => option.Value.Equals(value, StringComparison.OrdinalIgnoreCase));
		if (existing is not null) return existing;
		var option = new TextureEncodingOption(value, displayName);
		TextureEncodingOptions.Add(option);
		return option;
	}

	private static Task<IReadOnlyList<TexconvAdapter>> FindTextureAdaptersAsync()
	{
		var executable = Bc7Encoder.Locate(Environment.GetEnvironmentVariable("HD2_TEXCONV"));
		return executable is null ? Task.FromResult<IReadOnlyList<TexconvAdapter>>([]) : TexconvAdapters.ReadAsync(executable);
	}
}
