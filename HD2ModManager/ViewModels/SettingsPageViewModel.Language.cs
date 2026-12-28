using System.Diagnostics;
using System.Linq;
using System.Windows;
using HD2ModCore.Localization;
using HD2ModManager.Services;

namespace HD2ModManager.ViewModels;

// 作用：设置页的界面语言切换。文字在启动时确定，所以改动后需要重启。
public partial class SettingsPageViewModel
{
	private RelayCommand? _restartForLanguageCommand;
	private RelayCommand? _postponeLanguageRestartCommand;
	private bool _languageRestartPostponed;

	public bool IsLanguageSelectable => SettingsService.IsEnglishAvailable;

	public string Language
	{
		get => SettingsService.GetLanguage() ?? L.Language;
		set
		{
			if (string.IsNullOrEmpty(value) || value == Language) return;
			SettingsService.SetLanguage(value);
			_languageRestartPostponed = false;
			OnPropertyChanged(nameof(Language));
			OnPropertyChanged(nameof(IsLanguageRestartPending));
			OnPropertyChanged(nameof(LanguageRestartText));
			OnPropertyChanged(nameof(LanguageRestartButtonText));
			OnPropertyChanged(nameof(LanguagePostponeButtonText));
		}
	}

	// 以下三项用刚选中的语言，不用当前界面语言。
	public string LanguageRestartText => L.In(Language, "语言已更改，重启后生效。装备名称会在下次重建资产索引后更新。");
	public string LanguageRestartButtonText => L.In(Language, "立即重启");
	public string LanguagePostponeButtonText => L.In(Language, "稍后");

	public bool IsLanguageRestartPending => !_languageRestartPostponed && Language != L.Language;

	public RelayCommand RestartForLanguageCommand => _restartForLanguageCommand ??= new(RestartForLanguage);

	public RelayCommand PostponeLanguageRestartCommand => _postponeLanguageRestartCommand ??= new(() =>
	{
		_languageRestartPostponed = true;
		OnPropertyChanged(nameof(IsLanguageRestartPending));
	});

	private void RestartForLanguage()
	{
		if (_backgroundTasks?.Tasks.Any(task => task.IsActive) == true)
		{
			Views.AppDialog.Show(L.In(Language, "请等待后台任务完成后再重启。"), L.In(Language, "切换语言"), MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}
		if (Application.Current is not { MainWindow: { } window } application || Environment.ProcessPath is not { Length: > 0 } executable) return;
		// 走正常的「保存后关闭」流程。Exit 在设置写盘之后触发，新进程一定读得到刚选的语言。
		window.Closed += (_, _) =>
		{
			application.Exit += (_, _) => Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true })?.Dispose();
			application.Shutdown();
		};
		window.Close();
	}
}
