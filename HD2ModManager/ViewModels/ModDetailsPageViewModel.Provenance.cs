using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;
using HD2ModManager.Services;

namespace HD2ModManager.ViewModels;

public sealed class ProvenanceSourceItemViewModel
{
	public string Title { get; }
	public string BadgeText { get; }
	public string AuthorText { get; }
	public string? SafeUrl { get; }
	public string UrlDisplay { get; }
	public bool HasSafeUrl => !string.IsNullOrWhiteSpace(SafeUrl);
	public string CandidateIdNotice { get; }
	public bool HasCandidateIdNotice => !string.IsNullOrWhiteSpace(CandidateIdNotice);
	public string FileText { get; }
	public bool HasFileText => !string.IsNullOrWhiteSpace(FileText);
	public string LicenseExcerpt { get; }
	public bool HasLicenseExcerpt => !string.IsNullOrWhiteSpace(LicenseExcerpt);
	public string DeactivatedText { get; }
	public bool HasDeactivatedText => !string.IsNullOrWhiteSpace(DeactivatedText);
	public ICommand OpenUrlCommand { get; }

	public ProvenanceSourceItemViewModel(ProvenanceSourceRecord record)
	{
		ArgumentNullException.ThrowIfNull(record);
		Title = record.DisplayTitle;
		BadgeText = $"{ModProvenanceGame.DisplayName(record.SourceGame)} · {ModProvenanceRole.DisplayName(record.Role)}";

		if (!string.IsNullOrWhiteSpace(record.OriginalAuthor))
		{
			var ev = ModProvenanceEvidence.DescribeShort(record.AuthorEvidence);
			AuthorText = string.IsNullOrWhiteSpace(ev)
				? $"原作者 / 发布者：{record.OriginalAuthor}"
				: $"原作者 / 发布者：{record.OriginalAuthor}（{ev}）";
		}
		else
		{
			AuthorText = "原作者 / 发布者：未知";
		}

		SafeUrl = ModProvenanceService.SanitizeHttpUrl(record.SourceUrl);
		if (SafeUrl is not null)
		{
			var urlEv = ModProvenanceEvidence.DescribeShort(record.UrlEvidence);
			UrlDisplay = string.IsNullOrWhiteSpace(urlEv) ? SafeUrl : $"{SafeUrl}（{urlEv}）";
		}
		else
		{
			UrlDisplay = string.Empty;
		}

		CandidateIdNotice = SafeUrl is null && !string.IsNullOrWhiteSpace(record.CandidateWorkshopId)
			? $"候选 Workshop ID：{record.CandidateWorkshopId}（仅由孤立数字文件名推测，未验证）"
			: string.Empty;

		var fileParts = new System.Collections.Generic.List<string>();
		if (!string.IsNullOrWhiteSpace(record.OriginalFileName))
			fileParts.Add(record.OriginalFileName!);
		if (!string.IsNullOrWhiteSpace(record.OriginalVersion))
			fileParts.Add($"v{record.OriginalVersion}");
		if (!string.IsNullOrWhiteSpace(record.Sha256) && record.Sha256.Length >= 12)
			fileParts.Add($"SHA-256: {record.Sha256[..12]}…");
		FileText = fileParts.Count == 0 ? string.Empty : "原始文件：" + string.Join(" · ", fileParts);

		LicenseExcerpt = BuildExcerpt(record.LicenseNotes, 180);
		DeactivatedText = !record.IsActive && !string.IsNullOrWhiteSpace(record.DeactivatedReason)
			? $"退出原因：{record.DeactivatedReason}"
			: string.Empty;

		OpenUrlCommand = new RelayCommand(_ =>
		{
			var validated = ModProvenanceService.SanitizeHttpUrl(SafeUrl);
			if (validated is null) return;
			try
			{
				using var proc = Process.Start(new ProcessStartInfo(validated) { UseShellExecute = true });
			}
			catch (Exception exception)
			{
				LogService.Warn($"无法打开外部来源链接 {validated}：{exception.Message}");
			}
		}, _ => HasSafeUrl);
	}

	private static string BuildExcerpt(string? raw, int limit)
	{
		if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
		var singleLine = string.Join(" / ", raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
		if (singleLine.Length <= limit) return singleLine;
		return singleLine[..limit].TrimEnd() + "…";
	}
}

public sealed class ProvenanceStepItemViewModel
{
	public string StepText { get; }

	public ProvenanceStepItemViewModel(ProvenanceStepRecord step)
	{
		ArgumentNullException.ThrowIfNull(step);
		var date = step.LastExecutedUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
		var summary = !string.IsNullOrWhiteSpace(step.Summary)
			? step.Summary!
			: ModProvenanceOperation.DisplayName(step.Operation);
		var tool = string.IsNullOrWhiteSpace(step.ToolVersion)
			? step.ToolName
			: $"{step.ToolName} {step.ToolVersion}";
		var actor = string.IsNullOrWhiteSpace(step.Contributor)
			? $"{tool} 自动转换"
			: $"{tool} · 操作者：{step.Contributor}";
		var countSuffix = step.RunCount > 1 ? $"（连续执行 ×{step.RunCount}）" : string.Empty;
		StepText = $"[{date}] {summary} — {actor}{countSuffix}";
	}
}

public partial class ModDetailsPageViewModel
{
	private ModProvenanceDocument? _provenanceDocument;
	private RelayCommand? _copyProvenanceCreditsCommand;
	private int _provenanceLoadGeneration;

	public ObservableCollection<ProvenanceSourceItemViewModel> ActiveProvenanceSources { get; } = new();
	public ObservableCollection<ProvenanceSourceItemViewModel> HistoricalProvenanceSources { get; } = new();
	public ObservableCollection<ProvenanceStepItemViewModel> ProvenanceSteps { get; } = new();

	public RelayCommand CopyProvenanceCreditsCommand
		=> _copyProvenanceCreditsCommand ??= new RelayCommand(_ => CopyProvenanceCredits(), _ => CanCopyProvenanceCredits);

	public bool ShowProvenanceCard => (_provenanceDocument?.HasExportableAttribution == true) || IsVpkMod;
	public bool HasActiveProvenanceSources => ActiveProvenanceSources.Count > 0;
	public bool ShowEmptyActiveSourcesHint => !HasActiveProvenanceSources;
	public bool HasProvenanceSteps => ProvenanceSteps.Count > 0;
	public bool HasHistoricalProvenanceSources => HistoricalProvenanceSources.Count > 0;
	public string HistoricalProvenanceHeader => $"曾参与但已移出当前产物的历史来源（{HistoricalProvenanceSources.Count} 项）";
	public bool CanCopyProvenanceCredits => _provenanceDocument?.HasExportableAttribution == true;

	private void RefreshProvenance()
	{
		var generation = ++_provenanceLoadGeneration;
		var currentMod = Mod;
		if (currentMod is null || string.IsNullOrWhiteSpace(currentMod.SourcePath))
		{
			ApplyProvenanceDocument(null);
			return;
		}

		var modDirectory = _library.ResolveAbsolutePath(currentMod.SourcePath);
		if (string.IsNullOrWhiteSpace(modDirectory) || !Directory.Exists(modDirectory))
		{
			ApplyProvenanceDocument(null);
			return;
		}

		var modsRoot = _library.ModsRootDirectory;
		_ = Task.Run(async () =>
		{
			try
			{
				var doc = await ModProvenanceService.EnsurePersistedAsync(modDirectory, modsRoot).ConfigureAwait(false);
				RunOnUiThread(() =>
				{
					if (_disposed || generation != _provenanceLoadGeneration) return;
					ApplyProvenanceDocument(doc);
				});
			}
			catch (Exception exception)
			{
				LogService.Warn($"读取 Mod 来源追踪信息失败：{exception.Message}");
			}
		});
	}

	private void ApplyProvenanceDocument(ModProvenanceDocument? document)
	{
		_provenanceDocument = document;
		ActiveProvenanceSources.Clear();
		HistoricalProvenanceSources.Clear();
		ProvenanceSteps.Clear();

		if (document is not null)
		{
			foreach (var source in document.ActiveSources)
				ActiveProvenanceSources.Add(new ProvenanceSourceItemViewModel(source));
			foreach (var historical in document.HistoricalSources)
				HistoricalProvenanceSources.Add(new ProvenanceSourceItemViewModel(historical));
			foreach (var step in document.Steps)
				ProvenanceSteps.Add(new ProvenanceStepItemViewModel(step));
		}

		OnPropertyChanged(nameof(ShowProvenanceCard));
		OnPropertyChanged(nameof(HasActiveProvenanceSources));
		OnPropertyChanged(nameof(ShowEmptyActiveSourcesHint));
		OnPropertyChanged(nameof(HasProvenanceSteps));
		OnPropertyChanged(nameof(HasHistoricalProvenanceSources));
		OnPropertyChanged(nameof(HistoricalProvenanceHeader));
		OnPropertyChanged(nameof(CanCopyProvenanceCredits));
		CopyProvenanceCreditsCommand.RaiseCanExecuteChanged();
	}

	private void CopyProvenanceCredits()
	{
		if (_provenanceDocument is null) return;
		var text = ModProvenanceService.FormatCreditsText(Name, _provenanceDocument);
		if (string.IsNullOrWhiteSpace(text)) return;

		if (ClipboardService.TrySetText(text))
			_notifications?.Show("已复制来源与转换署名说明，可直接粘贴到发布页或说明文档。", NotificationLevel.Info);
		else
			_notifications?.Show("无法访问系统剪贴板，请稍后重试。", NotificationLevel.Warning);
	}
}
