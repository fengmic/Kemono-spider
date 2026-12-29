using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KemonoDownloader.Core;
using KemonoDownloader.Wpf.Services;

namespace KemonoDownloader.Wpf.ViewModels;

public partial class MainViewModel
{
    [RelayCommand(CanExecute = nameof(CanRunSettingsOperation))]
    private async Task SaveSettingsAsync()
    {
        if (ValidatePage?.Invoke(3) == false) return;
        try
        {
            var settings = Settings.Build() with
            {
                RequestTimeoutSeconds = _settingsStore.Current.RequestTimeoutSeconds,
                Workspace = new WorkspaceSettings { Theme = Settings.Theme, Compact = Settings.Compact, UiFontSize = Settings.UiFontSize }
            };
            KemonoRules.Validate(settings);
            await PersistAsync(settings);
            _networkClientProvider.Rebuild();
            Settings.Load(_settingsStore.Current);
            ApplyDefaults(_settingsStore.Current);
            SettingsApplied?.Invoke();
            Settings.StatusMessage = $"设置已保存，当前服务器：https://{_settingsStore.Current.Domain}";
            AddLog($"全局设置已保存，服务器已切换至 {_settingsStore.Current.Domain}。", LogLevel.Success);
        }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Settings.StatusMessage = Friendly(error);
            AddLog($"设置保存失败：{Friendly(error)}", LogLevel.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunSettingsOperation))]
    private void AddDomain()
    {
        var domain = KemonoRules.NormalizeDomain(Settings.NewDomain);
        if (!KemonoRules.IsValidDomain(domain))
        {
            Settings.StatusMessage = "请输入有效域名，例如 kemono.party";
            return;
        }

        if (!Settings.Domains.Contains(domain, StringComparer.OrdinalIgnoreCase)) Settings.Domains.Add(domain);
        Settings.SelectedDomain = domain;
        Settings.NewDomain = string.Empty;
        Settings.StatusMessage = $"已添加 {domain}，保存设置后生效";
    }

    [RelayCommand(CanExecute = nameof(CanRunSettingsOperation))]
    private void RemoveDomain()
    {
        var domain = Settings.SelectedDomain;
        if (AppSettings.DefaultDomains.Contains(domain, StringComparer.OrdinalIgnoreCase))
        {
            Settings.StatusMessage = "默认域名不能删除";
            return;
        }

        if (Settings.Domains.Remove(domain)) Settings.SelectedDomain = KemonoRules.DefaultDomain;
        Settings.StatusMessage = $"已删除 {domain}，保存设置后生效";
    }

    [RelayCommand(CanExecute = nameof(CanRunSettingsOperation))]
    private async Task ResetSettingsAsync()
    {
        if (!_dialogService.Confirm("确定恢复全部默认设置吗？", "恢复默认设置")) return;
        try
        {
            await PersistAsync(new AppSettings());
            Settings.Load(_settingsStore.Current);
            _networkClientProvider.Rebuild();
            ApplyDefaults(_settingsStore.Current);
            SettingsApplied?.Invoke();
            Settings.StatusMessage = "已恢复默认设置";
            AddLog("设置已恢复为默认值。", LogLevel.Information);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Settings.StatusMessage = $"重置失败：{e.Message}";
            AddLog(Settings.StatusMessage, LogLevel.Error);
        }
    }
}
